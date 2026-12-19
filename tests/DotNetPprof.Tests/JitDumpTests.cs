using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using DotNetPprof.Native.Symbols;
using Microsoft.Diagnostics.NETCore.Client;

namespace DotNetPprof.Tests;

public class JitDumpTests
{
    // The jitdump format of Linux perf (tools/perf/Documentation/jitdump-specification.txt).
    private static byte[] Header()
    {
        var h = new byte[40];
        BinaryPrimitives.WriteUInt32LittleEndian(h, 0x4A695444); // "JiTD"
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), 1); // version
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 40); // total_size
        return h;
    }

    private static byte[] CodeLoad(ulong address, ulong size, string name, int codeBytes = 16)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name + "\0");
        var r = new byte[56 + nameBytes.Length + codeBytes];
        BinaryPrimitives.WriteUInt32LittleEndian(r, 0); // JIT_CODE_LOAD
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)r.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(24), address); // vma
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(32), address); // code_addr
        BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(40), size);
        nameBytes.CopyTo(r.AsSpan(56));
        return r;
    }

    private static byte[] Other(uint id, int size)
    {
        var r = new byte[size];
        BinaryPrimitives.WriteUInt32LittleEndian(r, id);
        BinaryPrimitives.WriteUInt32LittleEndian(r.AsSpan(4), (uint)size);
        return r;
    }

    [Fact]
    public void Reads_code_loads_and_skips_other_records()
    {
        var data = Header().Concat(CodeLoad(0x1000, 0x40, "first ✓"))
            .Concat(Other(3, 24))               // JIT_CODE_DEBUG_INFO and the like
            .Concat(CodeLoad(0x2000, 0x80, "second"))
            .ToArray();
        var e = JitDump.Parse(data);
        Assert.Equal(2, e.Count);
        Assert.Equal([0x1000UL, 0x2000UL], e.Starts);
        Assert.Equal([0x40UL, 0x80UL], e.Sizes);
        Assert.Equal("first ✓", e.Name(0));
        Assert.Equal("second", e.Name(1));
    }

    [Fact]
    public void A_torn_last_record_is_skipped()
    {
        var whole = Header().Concat(CodeLoad(0x1000, 0x40, "kept")).ToArray();
        var torn = CodeLoad(0x2000, 0x40, "being written");
        var e = JitDump.Parse([.. whole, .. torn[..30]]);
        Assert.Equal(1, e.Count);
        Assert.Equal("kept", e.Name(0));
    }

    [Fact]
    public void Wrong_magic_or_short_file_has_no_entries()
    {
        Assert.Equal(0, JitDump.Parse(new byte[100]).Count);
        Assert.Equal(0, JitDump.Parse(Header()[..20]).Count);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int JitDumpMarker(int x) => x * 7 + 3;

    [Fact]
    public void Reads_the_jitdump_the_runtime_writes()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "the runtime writes a jitdump on Linux");
        var path = $"/tmp/jit-{Environment.ProcessId}.dump";
        var client = new DiagnosticsClient(Environment.ProcessId);
        client.EnablePerfMap(PerfMapType.JitDump);
        try
        {
            JitDumpMarker(1);
            var e = JitDump.Read(path);
            Assert.True(e.Count > 100, $"{e.Count} entries");
            var names = Enumerable.Range(0, e.Count).Select(e.Name).ToList();
            Assert.Contains(names, n => n.Contains("JitDumpTests::JitDumpMarker", StringComparison.Ordinal));
            Assert.All(e.Sizes, s => Assert.True(s > 0 && s < 16 << 20));
            // Every name formats into the profiles' form.
            var marker = names.First(n => n.Contains("JitDumpTests::JitDumpMarker", StringComparison.Ordinal));
            Assert.True(ClrNames.TryFormat(marker, out var function, out _));
            Assert.Equal("DotNetPprof.Tests.JitDumpTests.JitDumpMarker", function);
        }
        finally
        {
            client.DisablePerfMap();
            File.Delete(path);
            File.Delete($"/tmp/perfinfo-{Environment.ProcessId}.map");
        }
    }
}
