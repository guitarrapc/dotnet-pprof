namespace DotNetPprof.Tests;

/// <summary>The DebugInfo reader on System.Private.CoreLib, which the shared framework ships precompiled (ReadyToRun).</summary>
public class ReadyToRunTests
{
    private static readonly string CoreLib = typeof(object).Assembly.Location;

    [Fact]
    public void Reads_the_bounds_of_precompiled_methods()
    {
        var image = ReadyToRunImage.TryOpen(CoreLib);
        Assert.NotNull(image);
        var starts = image.MethodStarts.ToArray();
        Assert.True(starts.Length > 10_000, $"{starts.Length} methods");

        var withBounds = 0;
        foreach (var start in starts)
        {
            if (image.Bounds(start) is not { } b) continue;
            withBounds++;
            Assert.Equal(b.Native.Length, b.IL.Length);
            for (var i = 0; i < b.Native.Length; i++)
            {
                Assert.InRange(b.Native[i], 0, 1 << 20); // native offsets inside a method
                Assert.InRange(b.IL[i], -3, 1 << 20);    // an IL offset, or NO_MAPPING / PROLOG / EPILOG
                if (i > 0) Assert.True(b.Native[i] >= b.Native[i - 1]);
            }
        }
        // Nearly every precompiled method has its map (a few stubs and thunks do not).
        Assert.True(withBounds > starts.Length * 0.8, $"{withBounds} of {starts.Length}");
    }

    [Fact]
    public void An_unknown_start_or_an_IL_only_assembly_has_no_bounds()
    {
        var image = ReadyToRunImage.TryOpen(CoreLib)!;
        Assert.Null(image.Bounds(1));
        Assert.Null(ReadyToRunImage.TryOpen(typeof(ReadyToRunTests).Assembly.Location)); // the test assembly is IL only
        Assert.Null(ReadyToRunImage.TryOpen("/nonexistent.dll"));
    }

    [Fact]
    public void File_offsets_map_to_rvas_in_sections()
    {
        var image = ReadyToRunImage.TryOpen(CoreLib)!;
        Assert.Equal(-1, image.FileOffsetToRva(long.MaxValue));
        var rva = image.FileOffsetToRva(0x2000);
        Assert.True(rva >= 0x1000, $"rva {rva:x}");
    }
}
