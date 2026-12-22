using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Saves machine code that has no file on disk (JIT code, code generated into memfd or anonymous memory) as a
/// small ELF file, so <c>pprof -disasm</c> and <c>weblist</c> can disassemble it: one <c>.text</c> section and one
/// load segment at the code's runtime address, and a symbol per function. The profile points a mapping of
/// exactly that range at the file.
/// </summary>
internal static class CodeDump
{
    /// <summary>The most code one file holds; a wider spread of functions is cut to the part at the start.</summary>
    public const ulong MaxBytes = 64 << 20;

    /// <summary>Functions further apart than this go to separate files.</summary>
    public const ulong MaxGap = 64 << 10;

    public readonly record struct Function(ulong Start, ulong End, string Name);

    /// <summary>A file written: the range it covers, the file offset of its start, and the functions whose code it has.</summary>
    public readonly record struct Saved(string Path, ulong Start, ulong Limit, ulong Offset, IReadOnlyList<Function> Functions);

    /// <summary>
    /// Writes the code of <paramref name="functions"/> (one mapping's) to a file in <paramref name="directory"/>.
    /// Null when nothing could be read. The file's name has a hash of its content: another profile that sampled other
    /// functions there, or a later recording that found other code at the address, gets a file of its own, and the file a
    /// profile points at never changes.
    /// </summary>
    /// <param name="directory">Where the file goes (created if need be).</param>
    /// <param name="label">The mapping's name, for the file name.</param>
    /// <param name="functions">The functions to save, with the names the ELF symbols get.</param>
    /// <param name="bounds">The memory mapping the functions are in: the saved range is widened to whole pages inside it.</param>
    /// <param name="stillThere">Asked for each function (by its start) after its code was read: false when other code may have come there meanwhile.</param>
    public static Saved? Write(string directory, string label, IReadOnlyCollection<Function> functions,
        (ulong Start, ulong Limit) bounds, Func<ulong, bool>? stillThere = null)
    {
        var sorted = functions.Where(f => f.End > f.Start).OrderBy(f => f.Start).ToList();
        if (sorted.Count == 0) return null;
        var start = sorted[0].Start;
        var end = sorted.Max(f => f.End);
        if (end - start > MaxBytes)
        {
            end = start + MaxBytes;
            sorted = sorted.Where(f => f.End <= end).ToList();
            if (sorted.Count == 0) return null;
            end = sorted.Max(f => f.End);
        }
        // Whole pages, as a loader maps them: pprof (also the one in the Go toolchain) then finds the code's base.
        start = Math.Max(start & ~0xFFFUL, bounds.Start);
        end = Math.Min((end + 0xFFF) & ~0xFFFUL, bounds.Limit);

        var code = new byte[end - start];
        // A function on a page that cannot be read (freed meanwhile) is left out: its bytes would be zeros, which are instructions too.
        foreach (var page in ReadCode(start, code)) sorted.RemoveAll(f => f.Start < page + PageSize && f.End > page);
        if (stillThere is not null) sorted.RemoveAll(f => !stillThere(f.Start));
        if (sorted.Count == 0) return null;

        var machine = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => (ushort)62,     // EM_X86_64
            Architecture.Arm64 => (ushort)183,  // EM_AARCH64
            _ => (ushort)0,
        };
        if (machine == 0) return null;

        Directory.CreateDirectory(directory);
        var name = new StringBuilder();
        // The label can be a path: cut, so that the name stays one that a file can have.
        foreach (var c in label.Length > MaxLabel ? label[..MaxLabel] : label) name.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '_');
        var offset = 0x1000UL + (start & 0xFFF); // file offset and address agree modulo the page, as a loader wants
        var elf = Elf(machine, start, offset, code, sorted);
        var hash = Convert.ToHexStringLower(SHA256.HashData(elf).AsSpan(0, 8));
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(directory, $"{name.ToString().Trim('_')}-{start:x}-{hash}.elf"));
        // Its name says what is in it.
        if (new FileInfo(path) is { Exists: true } known && known.Length == elf.Length) return new Saved(path, start, end, offset, sorted);
        // Moved there whole: a pprof that reads the same file of an earlier profile sees no part of it.
        var temp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temp, elf);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return new Saved(path, start, end, offset, sorted);
    }

    private const int PageSize = 4096;
    private const int MaxLabel = 100;

    /// <summary>Copies the readable pages and returns the addresses of the others.</summary>
    private static List<ulong> ReadCode(ulong start, byte[] code)
    {
        var unread = new List<ulong>();
        for (var o = 0; o < code.Length;)
        {
            var address = start + (ulong)o;
            var n = (int)Math.Min(PageSize - (address & (PageSize - 1)), (ulong)(code.Length - o));
            if (!Sampling.Linux.LinuxInterop.TryRead(address, code.AsSpan(o, n))) unread.Add(address & ~(ulong)(PageSize - 1));
            o += n;
        }
        return unread;
    }

    private static byte[] Elf(ushort machine, ulong address, ulong codeOffset, byte[] code, List<Function> functions)
    {
        // Layout: ELF header, program header, (pad) code, .symtab, .strtab, .shstrtab, section headers.
        var strtab = new MemoryStream();
        strtab.WriteByte(0);
        var symtab = new MemoryStream();
        symtab.Write(new byte[24]); // the null symbol
        Span<byte> sym = stackalloc byte[24];
        foreach (var f in functions)
        {
            sym.Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(sym, (uint)strtab.Length);
            sym[4] = 0x12;                                            // STB_GLOBAL, STT_FUNC
            BinaryPrimitives.WriteUInt16LittleEndian(sym[6..], 1);    // in .text
            BinaryPrimitives.WriteUInt64LittleEndian(sym[8..], f.Start);
            BinaryPrimitives.WriteUInt64LittleEndian(sym[16..], f.End - f.Start);
            symtab.Write(sym);
            strtab.Write(Encoding.UTF8.GetBytes(f.Name));
            strtab.WriteByte(0);
        }
        var shstrtab = "\0.text\0.symtab\0.strtab\0.shstrtab\0"u8.ToArray();

        var symtabOffset = Align(codeOffset + (ulong)code.Length, 8);
        var strtabOffset = symtabOffset + (ulong)symtab.Length;
        var shstrtabOffset = strtabOffset + (ulong)strtab.Length;
        var shOffset = Align(shstrtabOffset + (ulong)shstrtab.Length, 8);
        var file = new byte[shOffset + 5 * 64];
        var s = file.AsSpan();

        // Elf64_Ehdr
        "\x7F"u8.CopyTo(s); "ELF"u8.CopyTo(s[1..]);
        s[4] = 2; s[5] = 1; s[6] = 1;                                  // 64-bit, little endian, version 1
        BinaryPrimitives.WriteUInt16LittleEndian(s[16..], 2);          // ET_EXEC
        BinaryPrimitives.WriteUInt16LittleEndian(s[18..], machine);
        BinaryPrimitives.WriteUInt32LittleEndian(s[20..], 1);
        BinaryPrimitives.WriteUInt64LittleEndian(s[32..], 64);         // e_phoff
        BinaryPrimitives.WriteUInt64LittleEndian(s[40..], shOffset);   // e_shoff
        BinaryPrimitives.WriteUInt16LittleEndian(s[52..], 64);         // e_ehsize
        BinaryPrimitives.WriteUInt16LittleEndian(s[54..], 56);         // e_phentsize
        BinaryPrimitives.WriteUInt16LittleEndian(s[56..], 1);          // e_phnum
        BinaryPrimitives.WriteUInt16LittleEndian(s[58..], 64);         // e_shentsize
        BinaryPrimitives.WriteUInt16LittleEndian(s[60..], 5);          // e_shnum
        BinaryPrimitives.WriteUInt16LittleEndian(s[62..], 4);          // e_shstrndx

        // Elf64_Phdr: PT_LOAD, R+X, the code at its runtime address
        var ph = s[64..];
        BinaryPrimitives.WriteUInt32LittleEndian(ph, 1);
        BinaryPrimitives.WriteUInt32LittleEndian(ph[4..], 5);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[8..], codeOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[16..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[24..], address);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[32..], (ulong)code.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[40..], (ulong)code.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(ph[48..], 0x1000);

        code.CopyTo(s[(int)codeOffset..]);
        symtab.ToArray().CopyTo(s[(int)symtabOffset..]);
        strtab.ToArray().CopyTo(s[(int)strtabOffset..]);
        shstrtab.CopyTo(s[(int)shstrtabOffset..]);

        // Elf64_Shdr: null, .text, .symtab, .strtab, .shstrtab
        void Section(int index, uint name, uint type, ulong flags, ulong addr, ulong offset, ulong size, uint link, uint info, ulong align, ulong entsize)
        {
            var h = file.AsSpan((int)(shOffset + (ulong)index * 64));
            BinaryPrimitives.WriteUInt32LittleEndian(h, name);
            BinaryPrimitives.WriteUInt32LittleEndian(h[4..], type);
            BinaryPrimitives.WriteUInt64LittleEndian(h[8..], flags);
            BinaryPrimitives.WriteUInt64LittleEndian(h[16..], addr);
            BinaryPrimitives.WriteUInt64LittleEndian(h[24..], offset);
            BinaryPrimitives.WriteUInt64LittleEndian(h[32..], size);
            BinaryPrimitives.WriteUInt32LittleEndian(h[40..], link);
            BinaryPrimitives.WriteUInt32LittleEndian(h[44..], info);
            BinaryPrimitives.WriteUInt64LittleEndian(h[48..], align);
            BinaryPrimitives.WriteUInt64LittleEndian(h[56..], entsize);
        }
        Section(1, 1, 1, 0x6, address, codeOffset, (ulong)code.Length, 0, 0, 16, 0);              // SHT_PROGBITS, ALLOC|EXECINSTR
        Section(2, 7, 2, 0, 0, symtabOffset, (ulong)symtab.Length, 3, 1, 8, 24);                  // SHT_SYMTAB, link .strtab, first global 1
        Section(3, 15, 3, 0, 0, strtabOffset, (ulong)strtab.Length, 0, 0, 1, 0);                  // SHT_STRTAB
        Section(4, 23, 3, 0, 0, shstrtabOffset, (ulong)shstrtab.Length, 0, 0, 1, 0);              // SHT_STRTAB
        return file;
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);
}
