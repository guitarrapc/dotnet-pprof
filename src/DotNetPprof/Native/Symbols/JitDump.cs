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

        /// <summary>Leaves out the methods whose name offset <paramref name="match"/> takes.</summary>
        public void RemoveAll(Func<uint, bool> match)
        {
            var kept = 0;
            for (var i = 0; i < Starts.Count; i++)
            {
                if (match(NameOffsets[i])) continue;
                (Starts[kept], Sizes[kept], NameOffsets[kept]) = (Starts[i], Sizes[i], NameOffsets[i]);
                kept++;
            }
            Starts.RemoveRange(kept, Starts.Count - kept);
            Sizes.RemoveRange(kept, Sizes.Count - kept);
            NameOffsets.RemoveRange(kept, NameOffsets.Count - kept);
        }

        public string Name(int i)
        {
            var bytes = Data.AsSpan((int)NameOffsets[i]);
            return Encoding.UTF8.GetString(bytes[..bytes.IndexOf((byte)0)]);
        }
    }

    public static Entries Read(string path)
    {
        byte[] data;
        // Before the open: a FIFO of another user at this name would block it for ever.
        if (!Native.FileOwner.MayOpen(path)) return new Entries();
        try
        {
            // The runtime may still be writing: read what is there, a torn last record is skipped.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            // The runtime writes this file as us; one owned by another user on a shared host was planted with false names.
            if (!OperatingSystem.IsWindows() && !Native.FileOwner.OwnedByCurrentUser(file.SafeFileHandle)) return new Entries();
            data = new byte[file.Length];
            file.ReadExactly(data);
        }
        catch (IOException) { return new Entries(); }
        catch (UnauthorizedAccessException) { return new Entries(); }
        return Parse(data);
    }

    /// <summary>Where the first record of a dump that begins with <paramref name="file"/> is; null when it is no dump.</summary>
    internal static int? HeaderSize(ReadOnlySpan<byte> file) =>
        file.Length >= 40 && BinaryPrimitives.ReadUInt32LittleEndian(file) == Magic && (int)BinaryPrimitives.ReadUInt32LittleEndian(file[8..]) is >= 40 and var size ? size : null;

    /// <summary>The code range of a record that loads a method with a name; <paramref name="record"/> may be cut after the name.</summary>
    internal static bool TryReadMethod(ReadOnlySpan<byte> record, out ulong start, out ulong size)
    {
        // id(4) total_size(4) time(8) pid(4) tid(4) vma(8) code_addr(8) code_size(8) code_index(8) name\0 code
        (start, size) = (0, 0);
        if (record.Length <= 56 || BinaryPrimitives.ReadUInt32LittleEndian(record) != CodeLoad || record[56..].IndexOf((byte)0) <= 0) return false;
        start = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
        size = BinaryPrimitives.ReadUInt64LittleEndian(record[40..]);
        return true;
    }

    internal static Entries Parse(byte[] data)
    {
        var entries = new Entries { Data = data };
        if (HeaderSize(data) is not { } pos) return entries;
        while (pos + 16 <= data.Length)
        {
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 4));
            if (size < 16 || pos + size > data.Length) break;
            if (TryReadMethod(data.AsSpan(pos, size), out var start, out var codeSize))
            {
                entries.Starts.Add(start);
                entries.Sizes.Add(codeSize);
                entries.NameOffsets.Add((uint)(pos + 56));
            }
            pos += size;
        }
        return entries;
    }
}
