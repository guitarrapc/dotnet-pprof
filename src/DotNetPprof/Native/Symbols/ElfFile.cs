using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Reads what a profile needs from a 64-bit little-endian ELF file: function symbols, the load segments
/// (to turn a runtime address into a symbol address), the GNU build id and the debug link.
/// NativeAOT publishes the symbols into a separate <c>.dbg</c> file by default (StripSymbols); it is
/// found through the debug link, next to the binary.
/// </summary>
internal sealed class ElfFile
{
    private const uint SHT_SYMTAB = 2;
    private const uint SHT_NOTE = 7;
    private const uint SHT_DYNSYM = 11;
    private const uint PT_LOAD = 1;
    private const uint NT_GNU_BUILD_ID = 3;

    public string Path { get; }
    public string? BuildId { get; private set; }
    public string? DebugLink { get; private set; }
    public SymbolTable Symbols { get; private set; } = SymbolTable.Empty;
    /// <summary>True when the symbols came from .symtab (all functions), false for .dynsym (exports only) or none.</summary>
    public bool HasFullSymbols { get; private set; }
    public IReadOnlyList<(ulong Offset, ulong VirtualAddress, ulong FileSize)> LoadSegments { get; private set; } = [];

    private Section[] _sections = [];
    private byte[] _sectionNames = [];
    private const ulong SHF_COMPRESSED = 0x800;

    private ElfFile(string path) => Path = path;

    /// <summary>True when the file has a section of this name.</summary>
    public bool HasSection(string name) => _sections.Any(s => CString(_sectionNames, (int)s.Name) == name);

    /// <summary>The contents of a section (decompressed when it is a zlib SHF_COMPRESSED one), or empty when there is none.</summary>
    public byte[] ReadSection(string name)
    {
        foreach (var s in _sections)
        {
            if (CString(_sectionNames, (int)s.Name) != name || s.Size == 0 || s.Size > int.MaxValue) continue;
            try
            {
                using var handle = File.OpenHandle(Path);
                var data = ReadAt(handle, s.Offset, (int)s.Size);
                if ((s.Flags & SHF_COMPRESSED) == 0) return data;
                // Elf64_Chdr: u32 type (1 = zlib); u32 reserved; u64 size; u64 alignment
                if (data.Length < 24 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 1) return [];
                var size = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
                if (size > int.MaxValue) return [];
                var output = new byte[size];
                using var zlib = new System.IO.Compression.ZLibStream(new MemoryStream(data, 24, data.Length - 24), System.IO.Compression.CompressionMode.Decompress);
                zlib.ReadExactly(output);
                return output;
            }
            catch (IOException) { return []; }
            catch (UnauthorizedAccessException) { return []; }
            catch (InvalidDataException) { return []; }
        }
        return [];
    }

    /// <summary>Reads the file. Returns null when it is not a 64-bit little-endian ELF file or cannot be read.</summary>
    public static ElfFile? TryRead(string path)
    {
        try
        {
            using var handle = File.OpenHandle(path);
            var elf = new ElfFile(path);
            return elf.Read(handle) ? elf : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    /// <summary>The address a symbol of this file has for a runtime address in a mapping of it.</summary>
    public bool TryToSymbolAddress(ulong address, ulong mappingStart, ulong mappingFileOffset, out ulong symbolAddress)
    {
        var fileOffset = address - mappingStart + mappingFileOffset;
        foreach (var (offset, vaddr, size) in LoadSegments)
        {
            if (fileOffset >= offset && fileOffset < offset + size)
            {
                symbolAddress = fileOffset - offset + vaddr;
                return true;
            }
        }
        symbolAddress = 0;
        return false;
    }

    private bool Read(SafeFileHandle handle)
    {
        var header = new byte[64];
        if (RandomAccess.Read(handle, header, 0) < 64) return false;
        if (header[0] != 0x7F || header[1] != 'E' || header[2] != 'L' || header[3] != 'F') return false;
        if (header[4] != 2 || header[5] != 1) return false; // ELFCLASS64, little endian

        var phoff = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x20));
        var shoff = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0x28));
        var phentsize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x36));
        var phnum = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x38));
        var shentsize = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x3A));
        var shnum = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x3C));
        var shstrndx = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x3E));

        if (phnum > 0 && phentsize >= 56)
        {
            var ph = ReadAt(handle, phoff, phnum * phentsize);
            var loads = new List<(ulong, ulong, ulong)>();
            for (var i = 0; i < phnum; i++)
            {
                var p = ph.AsSpan(i * phentsize);
                if (BinaryPrimitives.ReadUInt32LittleEndian(p) != PT_LOAD) continue;
                loads.Add((BinaryPrimitives.ReadUInt64LittleEndian(p[8..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(p[16..]),
                    BinaryPrimitives.ReadUInt64LittleEndian(p[32..])));
            }
            LoadSegments = loads;
        }

        if (shnum == 0 || shentsize < 64) return true;
        var sh = ReadAt(handle, shoff, shnum * shentsize);
        var sections = new Section[shnum];
        for (var i = 0; i < shnum; i++)
        {
            var s = sh.AsSpan(i * shentsize);
            sections[i] = new Section(
                BinaryPrimitives.ReadUInt32LittleEndian(s),
                BinaryPrimitives.ReadUInt32LittleEndian(s[4..]),
                BinaryPrimitives.ReadUInt64LittleEndian(s[8..]),
                BinaryPrimitives.ReadUInt64LittleEndian(s[24..]),
                BinaryPrimitives.ReadUInt64LittleEndian(s[32..]),
                BinaryPrimitives.ReadUInt32LittleEndian(s[40..]));
        }
        var names = shstrndx < shnum ? ReadAt(handle, sections[shstrndx].Offset, (int)sections[shstrndx].Size) : [];
        _sections = sections;
        _sectionNames = names;

        Section? symtab = null, dynsym = null;
        foreach (var s in sections)
        {
            var name = CString(names, (int)s.Name);
            if (s.Type == SHT_SYMTAB) symtab = s;
            else if (s.Type == SHT_DYNSYM) dynsym = s;
            else if (s.Type == SHT_NOTE && name == ".note.gnu.build-id") BuildId = ReadBuildId(ReadAt(handle, s.Offset, (int)s.Size));
            else if (name == ".gnu_debuglink")
            {
                var link = ReadAt(handle, s.Offset, (int)Math.Min(s.Size, 4096));
                DebugLink = CString(link, 0);
            }
        }

        var table = symtab ?? dynsym;
        if (table is { } t && t.Link < shnum)
        {
            var strings = ReadAt(handle, sections[t.Link].Offset, (int)sections[t.Link].Size);
            // The symbol entries are needed only while the table is built; the string table stays (the names).
            var raw = System.Buffers.ArrayPool<byte>.Shared.Rent((int)t.Size);
            try
            {
                var read = ReadInto(handle, t.Offset, raw.AsSpan(0, (int)t.Size));
                Symbols = Functions(raw.AsSpan(0, read), strings);
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(raw);
            }
            HasFullSymbols = symtab is not null;
        }
        return true;
    }

    private static SymbolTable Functions(ReadOnlySpan<byte> raw, byte[] strings)
    {
        var capacity = raw.Length / 24;
        var starts = new List<ulong>(capacity);
        var sizes = new List<ulong>(capacity);
        var names = new List<uint>(capacity);
        // Elf64_Sym: u32 name; u8 info; u8 other; u16 shndx; u64 value; u64 size
        for (var o = 0; o + 24 <= raw.Length; o += 24)
        {
            var info = raw[o + 4];
            var type = info & 0xF;
            if (type != 2 && type != 10) continue; // STT_FUNC, STT_GNU_IFUNC
            var shndx = BinaryPrimitives.ReadUInt16LittleEndian(raw[(o + 6)..]);
            if (shndx == 0) continue; // undefined (imported)
            var value = BinaryPrimitives.ReadUInt64LittleEndian(raw[(o + 8)..]);
            if (value == 0) continue;
            var name = BinaryPrimitives.ReadUInt32LittleEndian(raw[o..]);
            if (name >= strings.Length || strings[name] == 0) continue; // no name
            starts.Add(value);
            sizes.Add(BinaryPrimitives.ReadUInt64LittleEndian(raw[(o + 16)..]));
            names.Add(name);
        }
        return new SymbolTable(starts, sizes, names, strings);
    }

    private static string? ReadBuildId(byte[] note)
    {
        // Elf64_Nhdr: u32 namesz; u32 descsz; u32 type; name (aligned to 4); desc
        var o = 0;
        while (o + 12 <= note.Length)
        {
            var namesz = (int)BinaryPrimitives.ReadUInt32LittleEndian(note.AsSpan(o));
            var descsz = (int)BinaryPrimitives.ReadUInt32LittleEndian(note.AsSpan(o + 4));
            var type = BinaryPrimitives.ReadUInt32LittleEndian(note.AsSpan(o + 8));
            var desc = o + 12 + Align4(namesz);
            if (desc + descsz > note.Length) return null;
            if (type == NT_GNU_BUILD_ID) return Convert.ToHexStringLower(note, desc, descsz);
            o = desc + Align4(descsz);
        }
        return null;
    }

    private static int Align4(int n) => (n + 3) & ~3;

    private static int ReadInto(SafeFileHandle handle, ulong offset, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer[read..], (long)offset + read);
            if (n <= 0) break;
            read += n;
        }
        return read;
    }

    private static byte[] ReadAt(SafeFileHandle handle, ulong offset, int count)
    {
        if (count <= 0) return [];
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = RandomAccess.Read(handle, buffer.AsSpan(read), (long)offset + read);
            if (n <= 0) break;
            read += n;
        }
        return read == count ? buffer : buffer[..read];
    }

    private static string CString(byte[] bytes, int offset)
    {
        if (offset < 0 || offset >= bytes.Length) return "";
        var end = Array.IndexOf(bytes, (byte)0, offset);
        if (end < 0) end = bytes.Length;
        return Encoding.UTF8.GetString(bytes, offset, end - offset);
    }

    private readonly record struct Section(uint Name, uint Type, ulong Flags, ulong Offset, ulong Size, uint Link);
}
