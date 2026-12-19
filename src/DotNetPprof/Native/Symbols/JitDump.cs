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

    public static List<(ulong Start, ulong Size, string Name)> Read(string path)
    {
        var entries = new List<(ulong, ulong, string)>();
        byte[] data;
        try
        {
            // The runtime may still be writing: read what is there, a torn last record is skipped.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            data = new byte[file.Length];
            file.ReadExactly(data);
        }
        catch (IOException) { return entries; }
        catch (UnauthorizedAccessException) { return entries; }
        return Parse(data);
    }

    internal static List<(ulong Start, ulong Size, string Name)> Parse(ReadOnlySpan<byte> data)
    {
        var entries = new List<(ulong, ulong, string)>();
        if (data.Length < 40 || BinaryPrimitives.ReadUInt32LittleEndian(data) != Magic) return entries;
        var pos = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[8..]); // header total_size
        while (pos >= 40 && pos + 16 <= data.Length)
        {
            var id = BinaryPrimitives.ReadUInt32LittleEndian(data[pos..]);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[(pos + 4)..]);
            if (size < 16 || pos + size > data.Length) break;
            if (id == CodeLoad && size > 56)
            {
                // header(16) pid(4) tid(4) vma(8) code_addr(8) code_size(8) code_index(8) name\0 code
                var record = data.Slice(pos, size);
                var codeAddr = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
                var codeSize = BinaryPrimitives.ReadUInt64LittleEndian(record[40..]);
                var nameBytes = record[56..];
                var end = nameBytes.IndexOf((byte)0);
                if (end > 0) entries.Add((codeAddr, codeSize, Encoding.UTF8.GetString(nameBytes[..end])));
            }
            pos += size;
        }
        return entries;
    }
}
