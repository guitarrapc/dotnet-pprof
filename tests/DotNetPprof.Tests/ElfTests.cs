using System.Globalization;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>ElfFile against fixtures built by Fixtures/elf/build.sh, compared with what nm and readelf say.</summary>
public class ElfTests
{
    private static string Fixture(string name) => Path.Combine(AppContext.BaseDirectory, "Fixtures", "elf", name);

    private static (ulong Address, ulong Size, string Name)[] Nm() =>
        File.ReadAllLines(Fixture("fixture.nm")).Select(l => l.Split(' '))
            .Select(f => (ulong.Parse(f[0], NumberStyles.HexNumber), ulong.Parse(f[1], NumberStyles.HexNumber), f[2])).ToArray();

    [Fact]
    public void Reads_every_function_symbol_with_its_range()
    {
        var elf = ElfFile.TryRead(Fixture("fixture"));
        Assert.NotNull(elf);
        Assert.True(elf.HasFullSymbols);
        foreach (var (address, size, name) in Nm())
        {
            // First byte, last byte, and one past the end (another symbol or nothing).
            Assert.True(elf.Symbols.TryFind(address, out var first, out var start), name);
            Assert.Equal((name, address), (first, start));
            Assert.True(elf.Symbols.TryFind(address + size - 1, out var last, out _));
            Assert.Equal(name, last);
            if (elf.Symbols.TryFind(address + size, out var after, out _)) Assert.NotEqual(name, after);
        }
    }

    [Fact]
    public void Reads_build_id_and_load_segments()
    {
        var elf = ElfFile.TryRead(Fixture("fixture"))!;
        Assert.Equal(File.ReadAllText(Fixture("fixture.buildid")).Trim(), elf.BuildId);
        var load = File.ReadAllLines(Fixture("fixture.load")).Select(l => l.Split(' ').Select(x => Convert.ToUInt64(x, 16)).ToArray())
            .Select(f => (f[0], f[1], f[2])).ToArray();
        Assert.Equal(load, elf.LoadSegments);
    }

    [Fact]
    public void Stripped_binary_points_to_its_debug_file()
    {
        var stripped = ElfFile.TryRead(Fixture("fixture.stripped"))!;
        Assert.False(stripped.HasFullSymbols);
        Assert.Equal("fixture.debug", stripped.DebugLink);
        var debug = ElfFile.TryRead(Fixture("fixture.debug"))!;
        Assert.True(debug.HasFullSymbols);
        Assert.Equal(stripped.BuildId, debug.BuildId);
        var (address, _, name) = Nm().Single(s => s.Name == "beta");
        Assert.True(debug.Symbols.TryFind(address + 4, out var found, out _));
        Assert.Equal(name, found);
    }

    [Fact]
    public void Runtime_address_maps_to_symbol_address_through_the_load_segment()
    {
        var elf = ElfFile.TryRead(Fixture("fixture"))!;
        var (offset, vaddr, _) = elf.LoadSegments.First(s => s.VirtualAddress == 0x1000);
        // The text segment mapped at a random base, as the loader does with a PIE.
        const ulong mappingStart = 0x5555_5555_4000;
        var (address, _, _) = Nm().Single(s => s.Name == "alpha");
        var runtime = mappingStart + (address - vaddr);
        Assert.True(elf.TryToSymbolAddress(runtime, mappingStart, offset, out var symbolAddress));
        Assert.Equal(address, symbolAddress);
        Assert.False(elf.TryToSymbolAddress(mappingStart + 0x100000, mappingStart, offset, out _));
    }

    [Fact]
    public void Not_an_elf_file_is_null()
    {
        Assert.Null(ElfFile.TryRead(Fixture("fixture.c")));
        Assert.Null(ElfFile.TryRead(Fixture("missing")));
    }
}
