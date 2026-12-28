using DotNetPprof.Native.Sampling.Linux;
using DotNetPprof.Native.Sampling.MacOS;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Reads memory of this process that may not be mapped (any more): false then, where a plain read would end the app.
/// </summary>
internal static class ProcessMemory
{
    public static bool TryRead(ulong address, Span<byte> destination) =>
        OperatingSystem.IsMacOS() ? MacInterop.TryRead(address, destination) : LinuxInterop.TryRead(address, destination);

    public static bool ReadPointer(ulong address, out ulong value)
    {
        Span<byte> b = stackalloc byte[8];
        value = 0;
        if (!TryRead(address, b)) return false;
        value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(b);
        return true;
    }
}
