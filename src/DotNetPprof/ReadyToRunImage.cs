using System.Buffers.Binary;
using System.Reflection.PortableExecutable;

namespace DotNetPprof;

/// <summary>
/// The native-to-IL maps of the precompiled (ReadyToRun) methods of an assembly, read from its image: the runtime
/// sends IL maps only for JIT code, so without this an app published with PublishReadyToRun has no source lines
/// in OS-sampled profiles. Reads the DebugInfo section (a NativeArray indexed by runtime function, each entry a
/// nibble-encoded bounds table), as ILCompiler.Reflection.ReadyToRun (R2RDump) does.
/// </summary>
internal sealed class ReadyToRunImage
{
    private const uint Signature = 0x00525452; // "RTR"
    private const int SectionRuntimeFunctions = 102;
    private const int SectionDebugInfo = 105;
    private const int MaxMappingValue = -3; // ICorDebugInfo: NO_MAPPING -1, PROLOG -2, EPILOG -3

    private readonly byte[] _image;
    private readonly SectionHeader[] _sections;
    private readonly ushort _majorVersion;
    private readonly Dictionary<uint, int> _functionByStart = new(); // runtime function start RVA -> index
    private readonly int _debugInfoArray; // file offset of the NativeArray, or -1
    private readonly Dictionary<int, (int[] Native, int[] IL)?> _bounds = new();

    private ReadyToRunImage(byte[] image, SectionHeader[] sections, ushort majorVersion, int runtimeFunctions, int runtimeFunctionsSize,
        int functionSize, int debugInfoArray)
    {
        _image = image;
        _sections = sections;
        _majorVersion = majorVersion;
        _debugInfoArray = debugInfoArray;
        for (var i = 0; i * functionSize + 4 <= runtimeFunctionsSize; i++)
            _functionByStart.TryAdd(BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(runtimeFunctions + i * functionSize)), i);
    }

    /// <summary>Reads the image, or returns null when it is not a ReadyToRun image (or cannot be read).</summary>
    public static ReadyToRunImage? TryOpen(string path)
    {
        try
        {
            var image = File.ReadAllBytes(path);
            using var pe = new PEReader(new MemoryStream(image));
            var header = pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory;
            if (header is not { RelativeVirtualAddress: > 0 } dir) return null;
            var sections = pe.PEHeaders.SectionHeaders.ToArray();
            var at = RvaToOffset(sections, dir.RelativeVirtualAddress);
            if (at < 0 || BinaryPrimitives.ReadUInt32LittleEndian(image.AsSpan(at)) != Signature) return null;
            var major = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(at + 4));
            var count = BinaryPrimitives.ReadInt32LittleEndian(image.AsSpan(at + 12));
            int runtimeFunctions = -1, runtimeFunctionsSize = 0, debugInfo = -1;
            for (var i = 0; i < count; i++)
            {
                var s = image.AsSpan(at + 16 + i * 12);
                var type = BinaryPrimitives.ReadInt32LittleEndian(s);
                var rva = BinaryPrimitives.ReadInt32LittleEndian(s[4..]);
                var size = BinaryPrimitives.ReadInt32LittleEndian(s[8..]);
                if (type == SectionRuntimeFunctions) { runtimeFunctions = RvaToOffset(sections, rva); runtimeFunctionsSize = size; }
                else if (type == SectionDebugInfo) debugInfo = RvaToOffset(sections, rva);
            }
            if (runtimeFunctions < 0) return null;
            // RUNTIME_FUNCTION: begin, end, unwind on x64; begin, unwind elsewhere.
            // crossgen2 marks images for Linux / macOS / FreeBSD by XOR-ing the machine with an OS value.
            var machine = (ushort)pe.PEHeaders.CoffHeader.Machine;
            var amd64 = new ushort[] { 0, 0x7B79, 0x4644, 0xADC4, 0x1993 }.Any(os => (machine ^ os) == (ushort)Machine.Amd64);
            var functionSize = amd64 ? 12 : 8;
            return new ReadyToRunImage(image, sections, major, runtimeFunctions, runtimeFunctionsSize, functionSize, debugInfo);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>The start RVAs of the precompiled methods (the runtime functions).</summary>
    internal IEnumerable<uint> MethodStarts => _functionByStart.Keys;

    /// <summary>The RVA of a file offset, or -1 when it is in no section.</summary>
    public long FileOffsetToRva(long offset)
    {
        foreach (var s in _sections)
            if (offset >= s.PointerToRawData && offset < s.PointerToRawData + s.SizeOfRawData)
                return offset - s.PointerToRawData + s.VirtualAddress;
        return -1;
    }

    /// <summary>The native-to-IL map of the method whose code starts at <paramref name="startRva"/>, native offsets ascending.</summary>
    public (int[] Native, int[] IL)? Bounds(uint startRva)
    {
        if (_debugInfoArray < 0 || !_functionByStart.TryGetValue(startRva, out var index)) return null;
        if (_bounds.TryGetValue(index, out var cached)) return cached;
        (int[], int[])? result = null;
        try
        {
            if (TryGetAt(_debugInfoArray, (uint)index, out var offset)) result = ReadBounds(offset);
        }
        catch (Exception) { }
        _bounds[index] = result;
        return result;
    }

    private (int[] Native, int[] IL)? ReadBounds(uint offset)
    {
        // The entry may point back to an identical blob of another method (lookback).
        uint lookback = 0;
        var blob = DecodeUnsigned(offset, ref lookback);
        if (lookback != 0) blob = offset - lookback;
        var header = new Nibbles(_image, (int)blob);
        var boundsBytes = header.ReadUInt();
        header.ReadUInt(); // bytes of the variable info
        if (boundsBytes == 0) return null;
        var bounds = new Nibbles(_image, header.NextByte);
        var count = (int)bounds.ReadUInt();
        var native = new int[count];
        var il = new int[count];
        if (_majorVersion >= 16)
        {
            // Bit-packed entries: 2 bits source type, native offset delta, IL offset.
            var nativeBits = (int)bounds.ReadUInt() + 1;
            var ilBits = (int)bounds.ReadUInt() + 1;
            var entryBits = nativeBits + ilBits + 2;
            var mask = (1UL << entryBits) - 1;
            var at = bounds.NextByte;
            ulong bits = 0;
            var have = 0;
            uint previous = 0;
            for (var i = 0; i < count;)
            {
                bits |= (ulong)_image[at++] << have;
                have += 8;
                while (have >= entryBits && i < count)
                {
                    var entry = bits & mask;
                    bits >>= entryBits;
                    have -= entryBits;
                    entry >>= 2;
                    previous += (uint)(entry & ((1UL << nativeBits) - 1));
                    native[i] = (int)previous;
                    il[i] = (int)(entry >> nativeBits) + MaxMappingValue;
                    i++;
                }
            }
        }
        else
        {
            uint previous = 0;
            for (var i = 0; i < count; i++)
            {
                previous += bounds.ReadUInt();
                native[i] = (int)previous;
                il[i] = (int)bounds.ReadUInt() + MaxMappingValue;
                bounds.ReadUInt(); // source type
            }
        }
        Array.Sort(native, il);
        return (native, il);
    }

    private bool TryGetAt(int arrayOffset, uint index, out uint result)
    {
        // NativeArray (NativeFormat): a header with the count and the entry index size, then one root
        // offset per 16 entries, each the root of a small binary tree.
        const int blockSize = 16;
        result = 0;
        uint val = 0;
        var baseOffset = DecodeUnsigned((uint)arrayOffset, ref val);
        var count = val >> 2;
        var entryIndexSize = val & 3;
        if (index >= count) return false;
        var block = (int)(index / blockSize);
        uint offset = entryIndexSize switch
        {
            0 => _image[baseOffset + block],
            1 => BinaryPrimitives.ReadUInt16LittleEndian(_image.AsSpan((int)baseOffset + 2 * block)),
            _ => BinaryPrimitives.ReadUInt32LittleEndian(_image.AsSpan((int)baseOffset + 4 * block)),
        };
        offset += baseOffset;
        for (uint bit = blockSize >> 1; bit > 0; bit >>= 1)
        {
            uint v = 0;
            var next = DecodeUnsigned(offset, ref v);
            if ((index & bit) != 0)
            {
                if ((v & 2) != 0) { offset += v >> 2; continue; }
            }
            else if ((v & 1) != 0) { offset = next; continue; }
            if ((v & 3) == 0 && (v >> 2) == (index & (blockSize - 1))) { offset = next; break; }
            return false;
        }
        result = offset;
        return true;
    }

    private uint DecodeUnsigned(uint offset, ref uint value)
    {
        var i = (int)offset;
        uint b = _image[i];
        if ((b & 1) == 0) { value = b >> 1; return offset + 1; }
        if ((b & 2) == 0) { value = (b >> 2) | ((uint)_image[i + 1] << 6); return offset + 2; }
        if ((b & 4) == 0) { value = (b >> 3) | ((uint)_image[i + 1] << 5) | ((uint)_image[i + 2] << 13); return offset + 3; }
        if ((b & 8) == 0)
        {
            value = (b >> 4) | ((uint)_image[i + 1] << 4) | ((uint)_image[i + 2] << 12) | ((uint)_image[i + 3] << 20);
            return offset + 4;
        }
        if ((b & 16) == 0) { value = BinaryPrimitives.ReadUInt32LittleEndian(_image.AsSpan(i + 1)); return offset + 5; }
        throw new BadImageFormatException();
    }

    private static int RvaToOffset(SectionHeader[] sections, int rva)
    {
        foreach (var s in sections)
            if (rva >= s.VirtualAddress && rva < s.VirtualAddress + Math.Max(s.VirtualSize, s.SizeOfRawData))
                return rva - s.VirtualAddress + s.PointerToRawData;
        return -1;
    }

    /// <summary>CoreCLR's NibbleWriter encoding: each nibble gives 3 bits, its high bit says another follows.</summary>
    private struct Nibbles(byte[] data, int offset)
    {
        private int _offset = offset;
        private int _next = -1;

        public readonly int NextByte => _offset;

        private int Nibble()
        {
            if (_next >= 0) { var n = _next; _next = -1; return n; }
            var b = data[_offset++];
            _next = b >> 4;
            return b & 0xF;
        }

        public uint ReadUInt()
        {
            uint value = 0;
            int nibble;
            do
            {
                nibble = Nibble();
                value = (value << 3) + (uint)(nibble & 7);
            } while ((nibble & 8) != 0);
            return value;
        }
    }
}
