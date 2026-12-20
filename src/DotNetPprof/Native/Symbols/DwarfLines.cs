using System.Buffers.Binary;
using System.Text;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// The source line of an address, from the DWARF line table (<c>.debug_line</c>, versions 2 to 5) of an ELF file.
/// NativeAOT writes one for the app's managed code (into the <c>.dbg</c> file by default), so AOT frames get
/// their C# file and line. The whole table is decoded once into address-sorted rows.
/// </summary>
internal sealed class DwarfLines
{
    public static readonly DwarfLines Empty = new([], [], [], []);

    private readonly ulong[] _address;
    private readonly int[] _file;   // index into _files; -1 = end of a sequence (no line there)
    private readonly int[] _line;
    private readonly string[] _files;

    private DwarfLines(ulong[] address, int[] file, int[] line, string[] files)
    {
        _address = address;
        _file = file;
        _line = line;
        _files = files;
    }

    public int Count => _address.Length;

    /// <summary>The file and line of a symbol address.</summary>
    /// <param name="address">An address of the ELF file (a symbol address), not a runtime address.</param>
    /// <param name="file">The source file.</param>
    /// <param name="line">The line, from 1.</param>
    /// <param name="functionStart">
    /// The start of the function the address is in. A row before it belongs to another function: code without
    /// line info (a stub) or a prologue can follow a function in the same sequence. An address before the
    /// function's first row (its prologue) gets that first row, the line the function starts at.
    /// </param>
    /// <param name="functionEnd">The end of the function (exclusive).</param>
    public bool TryFind(ulong address, out string file, out int line, ulong functionStart = 0, ulong functionEnd = ulong.MaxValue)
    {
        file = "";
        line = 0;
        var i = Array.BinarySearch(_address, address);
        if (i < 0) i = ~i - 1;
        else while (i + 1 < _address.Length && _address[i + 1] == address) i++; // the last row at an address wins
        if (i < 0 || _address[i] < functionStart)
        {
            // The prologue: the first row of the function, if it has any (only for a function of known bounds).
            if (functionEnd == ulong.MaxValue) return false;
            i++;
            while (i < _address.Length && _address[i] < functionStart) i++;
            if (i >= _address.Length || _address[i] >= functionEnd) return false;
            while (i + 1 < _address.Length && _address[i + 1] == _address[i]) i++;
        }
        if (_file[i] < 0 || _line[i] <= 0) return false;
        file = _files[_file[i]];
        line = _line[i];
        return true;
    }

    /// <summary>Decodes a <c>.debug_line</c> section. <paramref name="lineStrings"/> is <c>.debug_line_str</c> and <paramref name="strings"/> <c>.debug_str</c> (DWARF 5 paths).</summary>
    public static DwarfLines Parse(ReadOnlySpan<byte> section, ReadOnlySpan<byte> lineStrings, ReadOnlySpan<byte> strings)
    {
        var rows = new List<(ulong Address, int File, int Line)>();
        var files = new List<string>();
        var fileIds = new Dictionary<string, int>(StringComparer.Ordinal);
        var offset = 0;
        while (offset + 4 <= section.Length)
        {
            var reader = new Reader(section, offset);
            ulong length = reader.U32();
            var dwarf64 = length == 0xFFFF_FFFF;
            if (dwarf64) length = reader.U64();
            var end = reader.Position + (long)length;
            if (length == 0 || end > section.Length || end <= offset) break;
            offset = (int)end;
            try
            {
                ParseUnit(section[..(int)end], reader, dwarf64, lineStrings, strings, rows, files, fileIds);
            }
            catch (FormatException) { } // a unit we cannot read: skip it, keep the others
        }

        // Stable sort keeps the order of rows at one address, so the last one there wins; the end of a sequence
        // goes first, so a sequence that starts where another ends keeps its first row.
        var order = Enumerable.Range(0, rows.Count).OrderBy(i => rows[i].Address).ThenBy(i => rows[i].File < 0 ? 0 : 1).ToArray();
        var address = new ulong[order.Length];
        var file = new int[order.Length];
        var line = new int[order.Length];
        for (var i = 0; i < order.Length; i++)
            (address[i], file[i], line[i]) = rows[order[i]];
        return new DwarfLines(address, file, line, [.. files]);
    }

    private static void ParseUnit(ReadOnlySpan<byte> unit, Reader r, bool dwarf64, ReadOnlySpan<byte> lineStrings, ReadOnlySpan<byte> strings,
        List<(ulong, int, int)> rows, List<string> files, Dictionary<string, int> fileIds)
    {
        var version = r.U16();
        if (version is < 2 or > 5) throw new FormatException();
        var addressSize = 8;
        if (version >= 5)
        {
            addressSize = r.U8();
            r.U8(); // segment selector size
        }
        var headerLength = dwarf64 ? (long)r.U64() : r.U32();
        var programStart = r.Position + headerLength;
        var minInstruction = r.U8();
        if (version >= 4) r.U8(); // maximum operations per instruction (VLIW only)
        var defaultIsStmt = r.U8() != 0;
        var lineBase = (sbyte)r.U8();
        var lineRange = r.U8();
        var opcodeBase = r.U8();
        if (lineRange == 0 || opcodeBase == 0) throw new FormatException();
        Span<byte> standardLengths = stackalloc byte[opcodeBase];
        for (var i = 1; i < opcodeBase; i++) standardLengths[i] = r.U8();

        // The unit's file table, as indexes into the shared list of paths.
        var directories = new List<string>();
        var fileTable = new List<int>();
        int Intern(string path)
        {
            if (!fileIds.TryGetValue(path, out var id))
            {
                fileIds[path] = id = files.Count;
                files.Add(path);
            }
            return id;
        }
        string Join(string dir, string name) =>
            name.StartsWith('/') || dir.Length == 0 ? name : dir.EndsWith('/') ? dir + name : dir + "/" + name;

        if (version >= 5)
        {
            foreach (var entry in EntryTable(ref r, unit, dwarf64, lineStrings, strings))
                directories.Add(entry.Path ?? "");
            foreach (var entry in EntryTable(ref r, unit, dwarf64, lineStrings, strings))
            {
                var dir = entry.Directory < (ulong)directories.Count ? directories[(int)entry.Directory] : "";
                fileTable.Add(Intern(Join(dir, entry.Path ?? "")));
            }
        }
        else
        {
            directories.Add(""); // 0: the compilation directory, which the line table does not name
            while (r.CString() is { Length: > 0 } dir) directories.Add(dir);
            fileTable.Add(-1); // files count from 1
            while (r.CString() is { Length: > 0 } name)
            {
                var dir = r.Uleb();
                r.Uleb(); // modification time
                r.Uleb(); // length
                fileTable.Add(Intern(Join(dir < (ulong)directories.Count ? directories[(int)dir] : "", name)));
            }
        }

        r.Position = programStart;
        ulong address = 0;
        long fileIndex = 1, line = 1;
        var isStmt = defaultIsStmt;
        int File() => fileIndex >= 0 && fileIndex < fileTable.Count ? fileTable[(int)fileIndex] : -1;
        void Row() => rows.Add((address, File(), (int)Math.Clamp(line, 0, int.MaxValue)));
        void Reset()
        {
            address = 0;
            fileIndex = 1;
            line = 1;
            isStmt = defaultIsStmt;
        }

        while (r.Position < unit.Length)
        {
            var op = r.U8();
            if (op >= opcodeBase)
            {
                var adjusted = op - opcodeBase;
                address += (ulong)(adjusted / lineRange * minInstruction);
                line += lineBase + adjusted % lineRange;
                Row();
                continue;
            }
            switch (op)
            {
                case 0: // extended
                    var length = (long)r.Uleb();
                    var next = r.Position + length;
                    if (length == 0) break;
                    var sub = r.U8();
                    switch (sub)
                    {
                        case 1: // DW_LNE_end_sequence
                            rows.Add((address, -1, 0));
                            Reset();
                            break;
                        case 2: // DW_LNE_set_address
                            address = addressSize == 4 ? r.U32() : r.U64();
                            break;
                        case 3: // DW_LNE_define_file (DWARF 2-4)
                            var name = r.CString();
                            var dir = r.Uleb();
                            fileTable.Add(Intern(Join(dir < (ulong)directories.Count ? directories[(int)dir] : "", name)));
                            break;
                    }
                    r.Position = next;
                    break;
                case 1: Row(); break;                                              // DW_LNS_copy
                case 2: address += r.Uleb() * minInstruction; break;               // DW_LNS_advance_pc
                case 3: line += r.Sleb(); break;                                   // DW_LNS_advance_line
                case 4: fileIndex = (long)r.Uleb(); break;                         // DW_LNS_set_file
                case 5: r.Uleb(); break;                                           // DW_LNS_set_column
                case 6: isStmt = !isStmt; break;                                   // DW_LNS_negate_stmt
                case 7: break;                                                     // DW_LNS_set_basic_block
                case 8: address += (ulong)((255 - opcodeBase) / lineRange * minInstruction); break; // DW_LNS_const_add_pc
                case 9: address += r.U16(); break;                                 // DW_LNS_fixed_advance_pc
                case 10: case 11: break;                                           // prologue end, epilogue begin
                default:
                    for (var i = 0; i < standardLengths[op]; i++) r.Uleb();
                    break;
            }
        }
    }

    private readonly record struct Entry(string? Path, ulong Directory);

    // DWARF 5 directory and file tables: a format (content type, form pairs), then the entries.
    private static List<Entry> EntryTable(ref Reader r, ReadOnlySpan<byte> unit, bool dwarf64, ReadOnlySpan<byte> lineStrings, ReadOnlySpan<byte> strings)
    {
        var formatCount = r.U8();
        Span<(ulong Type, ulong Form)> format = stackalloc (ulong, ulong)[formatCount];
        for (var i = 0; i < formatCount; i++) format[i] = (r.Uleb(), r.Uleb());
        var count = r.Uleb();
        if (count > (ulong)unit.Length) throw new FormatException();
        var entries = new List<Entry>((int)count);
        for (ulong e = 0; e < count; e++)
        {
            string? path = null;
            ulong directory = 0;
            foreach (var (type, form) in format)
            {
                string? text = null;
                ulong number = 0;
                switch (form)
                {
                    case 0x08: text = r.CString(); break;                                                  // DW_FORM_string
                    case 0x1F: text = CString(lineStrings, dwarf64 ? r.U64() : r.U32()); break;            // DW_FORM_line_strp
                    case 0x0E: text = CString(strings, dwarf64 ? r.U64() : r.U32()); break;                // DW_FORM_strp
                    case 0x0B: number = r.U8(); break;                                                     // DW_FORM_data1
                    case 0x05: number = r.U16(); break;                                                    // DW_FORM_data2
                    case 0x06: number = r.U32(); break;                                                    // DW_FORM_data4
                    case 0x07: number = r.U64(); break;                                                    // DW_FORM_data8
                    case 0x0F: number = r.Uleb(); break;                                                   // DW_FORM_udata
                    case 0x1E: r.Position += 16; break;                                                    // DW_FORM_data16 (MD5)
                    case 0x09: r.Position += (long)r.Uleb(); break;                                        // DW_FORM_block
                    default: throw new FormatException(); // a form we cannot size: give up on the unit
                }
                if (type == 1) path = text;           // DW_LNCT_path
                else if (type == 2) directory = number; // DW_LNCT_directory_index
            }
            entries.Add(new Entry(path, directory));
        }
        return entries;
    }

    private static string CString(ReadOnlySpan<byte> bytes, ulong offset)
    {
        if (offset >= (ulong)bytes.Length) return "";
        var rest = bytes[(int)offset..];
        var end = rest.IndexOf((byte)0);
        return Encoding.UTF8.GetString(end < 0 ? rest : rest[..end]);
    }

    private ref struct Reader(ReadOnlySpan<byte> data, long position)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        public long Position = position;

        private ReadOnlySpan<byte> Take(int n)
        {
            if (Position < 0 || Position + n > _data.Length) throw new FormatException();
            var span = _data.Slice((int)Position, n);
            Position += n;
            return span;
        }

        public byte U8() => Take(1)[0];
        public ushort U16() => BinaryPrimitives.ReadUInt16LittleEndian(Take(2));
        public uint U32() => BinaryPrimitives.ReadUInt32LittleEndian(Take(4));
        public ulong U64() => BinaryPrimitives.ReadUInt64LittleEndian(Take(8));

        public ulong Uleb()
        {
            ulong value = 0;
            for (var shift = 0; ; shift += 7)
            {
                var b = U8();
                if (shift < 64) value |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return value;
            }
        }

        public long Sleb()
        {
            long value = 0;
            var shift = 0;
            byte b;
            do
            {
                b = U8();
                if (shift < 64) value |= (long)(b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            if (shift < 64 && (b & 0x40) != 0) value |= -1L << shift;
            return value;
        }

        public string CString()
        {
            if (Position >= _data.Length) throw new FormatException();
            var rest = _data[(int)Position..];
            var end = rest.IndexOf((byte)0);
            if (end < 0) throw new FormatException();
            Position += end + 1;
            return Encoding.UTF8.GetString(rest[..end]);
        }
    }
}
