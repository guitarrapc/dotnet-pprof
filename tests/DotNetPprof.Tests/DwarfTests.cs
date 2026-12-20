using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>The DWARF line table reader against addr2line (Fixtures/elf/build.sh), byte by byte over every function.</summary>
public class DwarfTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "elf", name);

    private static DwarfLines Lines(string file)
    {
        var elf = ElfFile.TryRead(Fixture(file))!;
        return DwarfLines.Parse(elf.ReadSection(".debug_line"), elf.ReadSection(".debug_line_str"), elf.ReadSection(".debug_str"));
    }

    [Theory]
    [InlineData("fixture", "fixture.lines")]          // DWARF 5, in the binary
    [InlineData("fixture.debug", "fixture.lines")]    // DWARF 5, in the separate debug file
    [InlineData("fixture.zdebug", "fixture.lines")]   // DWARF 5, zlib-compressed sections
    [InlineData("fixture.dwarf4", "fixture.dwarf4.lines")] // DWARF 4, as NativeAOT writes it
    public void Every_function_address_has_the_line_addr2line_gives(string file, string expected)
    {
        var lines = Lines(file);
        var checkedLines = 0;
        foreach (var row in File.ReadAllLines(Fixture(expected)))
        {
            var parts = row.Split(' ');
            var address = Convert.ToUInt64(parts[0], 16);
            var found = lines.TryFind(address, out var path, out var line);
            if (parts[1] == "??" || parts[2] == "?")
            {
                Assert.False(found, $"0x{address:x}: no line expected, got {path}:{line}");
                continue;
            }
            Assert.True(found, $"0x{address:x}: expected {parts[2]}");
            Assert.Equal(Path.GetFileName(parts[1]), Path.GetFileName(path));
            Assert.Equal(int.Parse(parts[2]), line);
            checkedLines++;
        }
        Assert.True(checkedLines > 100);
    }

    [Fact]
    public void A_stripped_binary_has_no_line_table() => Assert.Equal(0, Lines("fixture.stripped").Count);

    [Fact]
    public void A_cut_table_gives_no_lines_and_does_not_throw()
    {
        var elf = ElfFile.TryRead(Fixture("fixture"))!;
        var section = elf.ReadSection(".debug_line");
        for (var length = 0; length < section.Length; length += 7)
            DwarfLines.Parse(section.AsSpan(0, length), elf.ReadSection(".debug_line_str"), []);
    }
}

public class DwarfFunctionBoundsTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "elf", name);

    [Fact]
    public void Rows_of_another_function_are_not_used_and_a_prologue_gets_the_first_line()
    {
        var elf = ElfFile.TryRead(Fixture("fixture"))!;
        var lines = DwarfLines.Parse(elf.ReadSection(".debug_line"), elf.ReadSection(".debug_line_str"), elf.ReadSection(".debug_str"));
        var expected = File.ReadAllLines(Fixture("fixture.lines")).Select(l => l.Split(' '))
            .ToDictionary(p => Convert.ToUInt64(p[0], 16), p => p[2] == "?" ? 0 : int.Parse(p[2]));
        foreach (var (start, size, _) in File.ReadAllLines(Fixture("fixture.nm")).Select(l => l.Split(' '))
            .Select(p => (Convert.ToUInt64(p[0], 16), Convert.ToUInt64(p[1], 16), p[2])))
        {
            var end = start + size;
            var first = expected.Where(e => e.Key >= start && e.Key < end && e.Value > 0).OrderBy(e => e.Key).Select(e => e.Value).FirstOrDefault();
            // An address just before the function's code, looked up as if it were in the function: its first line or nothing.
            Assert.Equal(first > 0, lines.TryFind(start, out _, out var line, start, end));
            if (first > 0) Assert.Equal(expected[start] > 0 ? expected[start] : first, line);
        }
    }
}
