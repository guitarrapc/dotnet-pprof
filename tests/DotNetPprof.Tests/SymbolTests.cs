using DotNetPprof.Native.Sampling;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

public class SymbolTableTests
{
    [Fact]
    public void Finds_the_symbol_that_contains_an_address()
    {
        var t = new SymbolTable([(0x3000UL, 0x10UL, "c"), (0x1000UL, 0x100UL, "a"), (0x2000UL, 0UL, "b")]);
        Assert.True(t.TryFind(0x1000, out var n, out var s)); Assert.Equal(("a", 0x1000UL), (n, s));
        Assert.True(t.TryFind(0x10ff, out n, out _)); Assert.Equal("a", n);
        Assert.False(t.TryFind(0x1100, out _, out _)); // a gap after a sized symbol
        Assert.True(t.TryFind(0x2fff, out n, out _)); Assert.Equal("b", n); // size 0: up to the next one
        Assert.False(t.TryFind(0x0fff, out _, out _));
        Assert.False(t.TryFind(0x3010, out _, out _));
    }

    [Fact]
    public void A_later_symbol_at_the_same_start_wins()
    {
        var starts = new List<ulong> { 0x1000, 0x1000, 0x1000 };
        var sizes = new List<ulong> { 0x10, 0x10, 0x10 };
        var t = new SymbolTable(starts, sizes, [0, 0, 0], [], ["old", "older?", "newest"]);
        Assert.True(t.TryFind(0x1004, out var n, out _));
        Assert.Equal("newest", n);
    }

    [Fact]
    public void Names_are_read_from_the_string_table_lazily()
    {
        var strings = "\0alpha\0beta\0"u8.ToArray();
        var t = new SymbolTable(new List<ulong> { 0x10, 0x20 }, new List<ulong> { 0x10, 0x10 }, [1, 7], strings);
        Assert.True(t.TryFind(0x25, out var n, out _));
        Assert.Equal("beta", n);
    }

    [Theory]
    [InlineData("7f0c1a000000-7f0c1a021000 r-xp 00001000 00:01 1234   /memfd:bbjit (deleted)", 0x7f0c1a000000UL, 0x7f0c1a021000UL, 0x1000UL, "/memfd:bbjit (deleted)")]
    [InlineData("55d4e2a00000-55d4e2a01000 r-xp 00000000 08:01 42 /usr/lib/x86_64-linux-gnu/libc.so.6", 0x55d4e2a00000UL, 0x55d4e2a01000UL, 0UL, "/usr/lib/x86_64-linux-gnu/libc.so.6")]
    [InlineData("7ffd1000-7ffd2000 r-xp 00000000 00:00 0                          [vdso]", 0x7ffd1000UL, 0x7ffd2000UL, 0UL, "[vdso]")]
    [InlineData("7f00-8f00 r-xp 00000000 00:00 0", 0x7f00UL, 0x8f00UL, 0UL, "")]
    public void Parses_executable_maps_lines(string line, ulong start, ulong limit, ulong offset, string path)
    {
        Assert.True(LinuxSymbolizer.TryParseMapsLine(System.Text.Encoding.UTF8.GetBytes(line), out var s, out var l, out var o, out var p));
        Assert.Equal((start, limit, offset, path), (s, l, o, System.Text.Encoding.UTF8.GetString(p)));
    }

    [Theory]
    [InlineData("7f0c1a000000-7f0c1a021000 rw-p 00000000 00:00 0 [heap]")] // not executable
    [InlineData("garbage")]
    [InlineData("")]
    public void Skips_other_maps_lines(string line) =>
        Assert.False(LinuxSymbolizer.TryParseMapsLine(System.Text.Encoding.UTF8.GetBytes(line), out _, out _, out _, out _));

    [Fact]
    public void Kernel_frames_resolve_to_their_names()
    {
        var s = new LinuxSymbolizer(perfMapPath: "/nonexistent/perf.map");
        Assert.Equal("[kernel]", s.Resolve(SampleSet.KernelFrame, false).Function);
        Assert.Equal("[kernel, not sampled]", s.Resolve(SampleSet.UnsampledKernelFrame, false).Function);
    }

    [Theory]
    [InlineData("/memfd:bbjit (deleted)", "[memfd:bbjit]")]
    [InlineData("/usr/lib/libfoo.so.1", "[libfoo.so.1]")]
    [InlineData("[anon]", "[anon]")]
    public void Unnamed_code_gets_the_name_of_its_mapping(string file, string label) =>
        Assert.Equal(label, LinuxSymbolizer.MappingLabel(file));
}

public class SampleSetTests
{
    [Fact]
    public void Equal_stacks_of_a_thread_and_epoch_merge()
    {
        var set = new SampleSet { PeriodNanos = 1000 };
        set.Add(1, [1, 2, 3]);
        set.Add(1, [1, 2, 3]);
        set.Add(1, [1, 2, 3], 1000, epoch: 4);
        set.Add(2, [1, 2, 3]);
        set.Add(1, [1, 2], 500);
        Assert.Equal(5, set.Samples);
        var stacks = set.Stacks.OrderBy(s => s.Tid).ThenBy(s => s.Epoch).ThenBy(s => s.Stack.Length).ToList();
        Assert.Equal(4, stacks.Count);
        Assert.Contains(stacks, s => s is { Tid: 1, Epoch: JitCodeHistory.LatestEpoch, Count: 2, Value: 2000 } && s.Stack.Length == 3);
        Assert.Contains(stacks, s => s is { Tid: 1, Epoch: 4, Count: 1, Value: 1000 });
        Assert.Contains(stacks, s => s is { Tid: 2, Count: 1 });
        Assert.Contains(stacks, s => s is { Tid: 1, Count: 1, Value: 500 } && s.Stack.Length == 2);
    }

    [Fact]
    public void The_stack_is_copied()
    {
        var set = new SampleSet { PeriodNanos = 1 };
        var scratch = new ulong[] { 7, 8 };
        set.Add(1, scratch);
        scratch[0] = 99;
        Assert.Equal([7UL, 8UL], set.Stacks.Single().Stack);
    }

    [Fact]
    public void Loss_ratio()
    {
        var set = new SampleSet { PeriodNanos = 1 } ;
        Assert.Equal(0, set.LossRatio);
        set.Records = 99;
        set.Lost = 1;
        Assert.Equal(0.01, set.LossRatio, 6);
    }
}

public class SampleIntervalsTests
{
    private long missing;

    [Fact]
    public void Each_sample_weighs_the_gap_to_the_next_one()
    {
        var w = SampleIntervals.Weights([0, 1_200_000, 2_500_000, 3_700_000], 1_000_000, ref missing);
        Assert.Equal([1_200_000L, 1_300_000L, 1_200_000L, 1_200_000L], w); // the last one gets the median gap
        Assert.Equal(0, missing);
    }

    [Fact]
    public void A_long_pause_is_cut_to_the_median()
    {
        var w = SampleIntervals.Weights([0, 1_000_000, 2_000_000, 50_000_000, 51_000_000], 1_000_000, ref missing);
        Assert.Equal(1_000_000, w[2]);
        Assert.Equal(47_000_000, missing); // counted, so that the profile can say it
    }

    [Fact]
    public void One_or_no_sample_gets_the_nominal_interval()
    {
        Assert.Empty(SampleIntervals.Weights([], 1_000_000, ref missing));
        Assert.Equal([1_000_000L], SampleIntervals.Weights([5], 1_000_000, ref missing));
    }
}

public class AllocationEstimateTests
{
    [Theory]
    [InlineData(24L)]
    [InlineData(1000L)]
    [InlineData(100_024L)]
    [InlineData(10_000_000L)]
    public void A_sampled_object_stands_for_the_inverse_of_its_sampling_probability(long size)
    {
        // Each byte is a trial with p = 1/102400: an object is sampled with 1 - (1 - p)^size.
        var probability = 1 - Math.Pow(1 - 1.0 / 102400, size);
        var (objects, bytes) = ProfileConverter.AllocationEstimate(size);
        Assert.Equal(1 / probability, objects, 1e-6 * objects);
        Assert.Equal(size / probability, bytes, 1e-6 * bytes);
        Assert.True(objects >= 1);
    }

    [Fact]
    public void Small_objects_stand_for_about_100_KB_each() =>
        Assert.InRange(ProfileConverter.AllocationEstimate(24).Bytes, 102_400, 102_430);

    [Fact]
    public void An_empty_size_stands_for_nothing() => Assert.Equal((0.0, 0.0), ProfileConverter.AllocationEstimate(0));
}

public class TruncationTests
{
    [Fact]
    public void The_truncated_frame_resolves_to_its_name() =>
        Assert.Equal("[truncated]", new LinuxSymbolizer(perfMapPath: "/nonexistent").Resolve(SampleSet.TruncatedFrame, true).Function);
}
