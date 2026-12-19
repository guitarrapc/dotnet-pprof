using System.Buffers.Binary;
using System.Text;

namespace DotNetPprof.Native.Symbols;

/// <summary>
/// Reads the code ranges of a jitdump file (<c>/tmp/jit-&lt;pid&gt;.dump</c>, the format of Linux perf).
/// .NET writes one with DOTNET_PerfMapEnabled=1 or 2, or when asked through the diagnostics port. Unlike the
/// perf map it also lists the ReadyToRun (precompiled) methods in use, such as most of System.Private.CoreLib.
/// </summary>
internal static class JitDump
{
    private const uint Magic = 0x4A695444; // "JiTD"
    private const uint CodeLoad = 0;

    /// <summary>The code ranges of the file; the names stay in its bytes until a sample needs one (see <see cref="SymbolTable"/>).</summary>
    public sealed class Entries
    {
        public byte[] Data { get; init; } = [];
        public List<ulong> Starts { get; } = [];
        public List<ulong> Sizes { get; } = [];
        /// <summary>Where each name starts in <see cref="Data"/>, null-terminated.</summary>
        public List<uint> NameOffsets { get; } = [];
        public int Count => Starts.Count;

        public string Name(int i)
        {
            var bytes = Data.AsSpan((int)NameOffsets[i]);
            return Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        }
    }

    public static Entries Read(string path)
    {
        byte[] data;
        try
        {
            // The runtime may still be writing: read what is there, a torn last record is skipped.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            data = new byte[file.Length];
            file.ReadExactly(data);
        }
        catch (IOException) { return new Entries(); }
        catch (UnauthorizedAccessException) { return new Entries(); }
        return Parse(data);
    }

    internal static Entries Parse(byte[] data)
    {
        var entries = new Entries { Data = data };
        if (data.Length < 40 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) return entries;
        var pos = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8)); // header total_size
        while (pos >= 40 && pos + 16 <= data.Length)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            if (size < 16 || pos + size > data.Length) break;
            if (id == CodeLoad && size > 56)
            {
                // header(16) pid(4) tid(4) vma(8) code_addr(8) code_size(8) code_index(8) name\0 code
                var record = data.AsSpan(pos, size);
                var end = record[56..].IndexOf((byte)0);
                if (end > 0)
                {
                    entries.Starts.Add(BinaryPrimitives.ReadUInt64LittleEndian(record[32..]));
                    entries.Sizes.Add(BinaryPrimitives.ReadUInt64LittleEndian(record[40..]));
                    entries.NameOffsets.Add((uint)(pos + 56));
                }
            }
            pos += size;
        }
        return entries;
    }
}
