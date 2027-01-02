using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Native.Sampling;

/// <summary>
/// Finds the caller of a .NET OSR method (x64), which a frame-pointer walk steps over (the kernel's on Linux, the sampler's on
/// macOS). The runtime moves a long loop to optimized code while it runs: that code gets a frame of its own below the one of
/// the tier-0 code, with the tier-0 code as its return address but with the frame pointer of the tier-0 code's
/// <em>caller</em>. So the walk goes OSR code, tier-0 code, caller's caller. The caller's own return address is still on the
/// stack, in the tier-0 frame.
/// </summary>
/// <remarks>
/// It reads only a copy of the stack that was made with the sample. What is on the stack some milliseconds later can be the
/// next call, from another caller, with every address the same: then its caller would get the time.
/// </remarks>
internal sealed class OsrCallers(JitCodeHistory methods)
{
    public static bool Supported => RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // By return address into tier-0 code: see FramePointerOffset. Null where it is no patchpoint.
    private readonly Dictionary<ulong, int?> _frameOffsets = [];
    private int _reuses; // of code memory, when the offsets were read: another method can be at any of the addresses after one more
    private readonly (ulong Start, ulong End)[] _runtime = OperatingSystem.IsMacOS() ? [] : RuntimeCode();

    /// <summary>For tests: in place of <see cref="ReadFramePointerOffset"/>.</summary>
    internal Func<ulong, int?>? ReadOffset { get; init; }

    /// <summary>
    /// Appends the callers found to the <paramref name="n"/> frames in <paramref name="stack"/>, tagged
    /// (<see cref="SampleSet.OsrCaller"/>). Returns the new length. <paramref name="memory"/> is what the stack had from
    /// <paramref name="stackPointer"/> on, and <paramref name="framePointer"/> the register, when the sample was taken.
    /// </summary>
    public int Append(Span<ulong> stack, int n, ulong framePointer, ulong stackPointer, ReadOnlySpan<ulong> memory)
    {
        var frames = n;
        // The same walk again. The first frame is the sampled address, under the kernel's where the thread was in it.
        var i = 1;
        if (n > 1 && stack[0] == SampleSet.KernelFrame) i = 2;
        for (; i + 1 < frames && i <= SampleSet.MaxOsrCallerFrame && n < stack.Length; i++)
        {
            if (!Word(framePointer, memory, out var next) || !Word(framePointer + 8, memory, out var returnAddress) || returnAddress != stack[i]) break;
            if (FramePointerOffset(returnAddress) is { } offset)
            {
                // The tier-0 code's stack pointer is just above its return address. Where its frame pointer points, it has saved its caller's.
                var tier0 = framePointer + 16 + (ulong)offset;
                if (Word(tier0, memory, out var saved) && saved == next && Word(tier0 + 8, memory, out var caller) && caller is > 0 and < SampleSet.MaxAddress)
                    stack[n++] = SampleSet.OsrCaller(i, caller);
            }
            if (next <= framePointer) break;
            framePointer = next;
        }
        return n;

        bool Word(ulong address, ReadOnlySpan<ulong> memory, out ulong value)
        {
            value = 0;
            var at = address - stackPointer;
            if (address < stackPointer || (at & 7) != 0 || at / 8 >= (ulong)memory.Length) return false;
            value = memory[(int)(at / 8)];
            return true;
        }
    }

    /// <summary>
    /// For an address in tier-0 code just after a call into the runtime (a patchpoint is one): how far above its stack
    /// pointer the method's frame pointer is, from the prologue. Null for any other address.
    /// </summary>
    private int? FramePointerOffset(ulong returnAddress)
    {
        var reuses = methods.Reuses;
        if (reuses != _reuses)
        {
            _frameOffsets.Clear();
            _reuses = reuses;
        }
        if (_frameOffsets.TryGetValue(returnAddress, out var known)) return known;
        if (ReadOffset is not null) return _frameOffsets[returnAddress] = ReadOffset(returnAddress);
        // Not kept: the jitdump may say later what is there.
        if (methods.StartOf(returnAddress - 1) is not { } start) return null;
        return _frameOffsets[returnAddress] = ReadFramePointerOffset(returnAddress, start);
    }

    private int? ReadFramePointerOffset(ulong returnAddress, ulong start)
    {
        if (X64.CallTarget(returnAddress) is not { } target || !(InRuntime(target) || (X64.JumpTarget(target) is { } next && InRuntime(next)))) return null;
        return X64.FramePointerOffset(start);
    }

    private bool InRuntime(ulong address)
    {
        if (OperatingSystem.IsMacOS())
            return MacInterop.TryFindImage(address, out var image, out _) && (image.EndsWith("/libcoreclr.dylib", StringComparison.Ordinal) || image == Environment.ProcessPath);
        foreach (var (start, end) in _runtime)
            if (address >= start && address < end) return true;
        return false;
    }

    // libcoreclr.so, or the executable of a single-file app, which has the runtime in it.
    private static (ulong, ulong)[] RuntimeCode()
    {
        var executable = Environment.ProcessPath;
        var found = new List<(ulong, ulong)>();
        try
        {
            foreach (var line in File.ReadLines("/proc/self/maps"))
                if (LinuxSymbolizer.TryParseMapsLine(System.Text.Encoding.UTF8.GetBytes(line), out var start, out var limit, out _, out var path) &&
                    System.Text.Encoding.UTF8.GetString(path) is var file && (file.EndsWith("/libcoreclr.so", StringComparison.Ordinal) || file == executable))
                    found.Add((start, limit));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return [.. found];
    }
}
