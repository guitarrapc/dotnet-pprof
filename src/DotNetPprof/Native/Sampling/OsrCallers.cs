using System.Buffers.Binary;
using System.Runtime.InteropServices;
using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Sampling.MacOS;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Native.Sampling;

/// <summary>
/// Finds the caller of a .NET OSR method (x64), which a frame-pointer walk steps over (the kernel's on Linux, the sampler's on macOS). The runtime moves a long
/// loop to optimized code while it runs: that code gets a frame of its own below the one of the tier-0 code, with the
/// tier-0 code as its return address but with the frame pointer of the tier-0 code's <em>caller</em>. So the walk goes
/// OSR code, tier-0 code, caller's caller. The caller's own return address is still on the stack, in the tier-0 frame.
/// </summary>
/// <remarks>
/// The reader looks for it some milliseconds after the sample, when the thread has run on. What it reads counts only when
/// the frames are still those of the sample: the return address into the tier-0 code is there, the frame pointer next to
/// it is the one of a frame with the sampled return address, and the tier-0 frame (its size is in the method's prologue)
/// saved that same frame pointer. Otherwise the stack stays as the kernel gave it.
/// </remarks>
internal sealed class OsrCallers(JitCodeHistory methods)
{
    public static bool Supported => RuntimeInformation.ProcessArchitecture == Architecture.X64;

    // How far above the stack pointer the frame is looked for: the OSR method may have called others.
    private const int Window = 32 * 1024, Page = 4096;

    private readonly byte[] _stack = new byte[Window];
    private readonly Dictionary<ulong, int?> _frameOffsets = []; // by return address: null where it is no patchpoint
    private readonly (ulong Start, ulong End)[] _runtime = OperatingSystem.IsMacOS() ? [] : RuntimeCode();

    /// <summary>Appends the callers found to the <paramref name="n"/> frames in <paramref name="stack"/>, tagged (<see cref="SampleSet.OsrCaller"/>). Returns the new length.</summary>
    public int Append(Span<ulong> stack, int n, ulong stackPointer)
    {
        var frames = n;
        for (var i = 1; i + 1 < frames && i <= SampleSet.MaxOsrCallerFrame && n < stack.Length; i++)
        {
            if (FramePointerOffset(stack[i]) is not { } offset) continue;
            if (Find(stackPointer, stack[i], stack[i + 1], offset) is { } caller) stack[n++] = SampleSet.OsrCaller(i, caller);
        }
        return n;
    }

    private ulong? Find(ulong stackPointer, ulong tier0, ulong callersCaller, int offset)
    {
        if ((stackPointer & 7) != 0) return null;
        var read = 0;
        for (var at = 0; ; at += 8)
        {
            if (at + 8 > read)
            {
                // Page by page: the stack may end before the window does.
                var size = Math.Min(Page - (int)((stackPointer + (ulong)read) & (Page - 1)), Window - read);
                if (size < 8 || !ProcessMemory.TryRead(stackPointer + (ulong)read, _stack.AsSpan(read, size))) return null;
                read += size;
            }
            if (at == 0 || Word(at) != tier0) continue;
            var framePointer = Word(at - 8);
            var saved = stackPointer + (ulong)at + 8 + (ulong)offset; // where the tier-0 code pushed it
            if (framePointer <= saved || !ProcessMemory.ReadPointer(framePointer + 8, out var above) || above != callersCaller) continue;
            if (ProcessMemory.ReadPointer(saved, out var pushed) && pushed == framePointer &&
                ProcessMemory.ReadPointer(saved + 8, out var caller) && caller is > 0 and < SampleSet.MaxAddress) return caller;
        }

        ulong Word(int offset) => BinaryPrimitives.ReadUInt64LittleEndian(_stack.AsSpan(offset));
    }

    /// <summary>
    /// For an address in tier-0 code just after a call into the runtime (a patchpoint is one): how far above its stack
    /// pointer the method's frame pointer is, from the prologue. Null for any other address.
    /// </summary>
    private int? FramePointerOffset(ulong returnAddress)
    {
        if (_frameOffsets.TryGetValue(returnAddress, out var known)) return known;
        return _frameOffsets[returnAddress] = Read();

        int? Read()
        {
            if (methods.StartOf(returnAddress - 1) is not { } start) return null;
            if (X64.CallTarget(returnAddress) is not { } target || !(InRuntime(target) || (X64.JumpTarget(target) is { } next && InRuntime(next)))) return null;
            return X64.FramePointerOffset(start);
        }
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
