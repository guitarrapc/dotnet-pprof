using DotNetPprof.Native.Sampling.Linux;

namespace DotNetPprof.Tests;

/// <summary>Event names to perf_event_attr type and config, as include/uapi/linux/perf_event.h and perf list have them.</summary>
public class PerfEventTests
{
    [Theory]
    [InlineData("cycles", 0u, 0x0UL)]
    [InlineData("instructions", 0u, 0x1UL)]
    [InlineData("cache-misses", 0u, 0x3UL)]
    [InlineData("branch-misses", 0u, 0x5UL)]
    [InlineData("ref-cycles", 0u, 0x9UL)]
    [InlineData("page-faults", 1u, 0x2UL)]
    [InlineData("minor-faults", 1u, 0x5UL)]
    [InlineData("major-faults", 1u, 0x6UL)]
    [InlineData("L1-dcache-loads", 3u, 0x00000UL)]
    [InlineData("L1-dcache-load-misses", 3u, 0x10000UL)]
    [InlineData("LLC-load-misses", 3u, 0x10002UL)]
    [InlineData("LLC-store-misses", 3u, 0x10102UL)]
    [InlineData("dTLB-load-misses", 3u, 0x10003UL)]
    [InlineData("iTLB-load-misses", 3u, 0x10004UL)]
    [InlineData("r01c4", 4u, 0x1c4UL)]
    public void A_name_gives_the_type_and_config_perf_uses(string name, uint type, ulong config)
    {
        var e = PerfEvents.Parse(name, 0);
        Assert.Equal((name, type, config), (e.Name, e.Type, e.Config));
        Assert.True(e.Period > 0);
    }

    [Fact]
    public void Default_periods_are_per_kind_and_a_given_period_wins()
    {
        // At the kernel's default limit of 100000 samples per second.
        Assert.Equal(1_000_003, PerfEvents.DefaultPeriod(0, 0, 100_000));       // cycles
        Assert.Equal(1_000_003, PerfEvents.DefaultPeriod(0, 1, 100_000));       // instructions
        Assert.Equal(10_007, PerfEvents.DefaultPeriod(3, 0x10003, 100_000));    // dTLB-load-misses
        Assert.Equal(100_003, PerfEvents.DefaultPeriod(3, 0x00002, 100_000));   // LLC-loads
        Assert.Equal(1, PerfEvents.DefaultPeriod(1, 2, 100_000));               // page-faults
        Assert.Equal(500, PerfEvents.Parse("cycles", 500).Period);
    }

    [Fact]
    public void A_low_sample_rate_limit_raises_the_default_periods_so_the_kernel_does_not_throttle()
    {
        // WSL2 had kernel.perf_event_max_sample_rate 1750: the defaults above were throttled there, these were not.
        Assert.Equal(13_729_979, PerfEvents.DefaultPeriod(0, 0, 1750));         // cycles: 6e9/s over 437
        Assert.Equal(54_919_909, PerfEvents.DefaultPeriod(0, 1, 1750));         // instructions
        Assert.Equal(457_667, PerfEvents.DefaultPeriod(3, 0x10003, 1750));      // dTLB-load-misses
        Assert.Equal(1, PerfEvents.DefaultPeriod(1, 5, 1750));                  // faults are not throttled: each one
        Assert.All(new[] { 13_729_979L, 54_919_909L, 457_667L }, p => Assert.Equal(1, p % 2));
    }

    [Fact]
    public void Only_hardware_events_need_a_PMU()
    {
        Assert.True(PerfEvents.Parse("cycles", 0).NeedsPmu);
        Assert.True(PerfEvents.Parse("dTLB-load-misses", 0).NeedsPmu);
        Assert.False(PerfEvents.Parse("minor-faults", 0).NeedsPmu);
    }

    [Theory]
    [InlineData("cycle")]
    [InlineData("dTLB-load-miss")]
    [InlineData("rxyz")]
    public void An_unknown_name_is_refused_with_the_known_ones(string name)
    {
        var e = Assert.Throws<ArgumentException>(() => PerfEvents.Parse(name, 0));
        Assert.Contains("dTLB-load-misses", e.Message);
    }

    [Fact]
    public void A_negative_period_is_refused() => Assert.Throws<ArgumentOutOfRangeException>(() => PerfEvents.Parse("cycles", -1));

    [Fact]
    public void Cpu_lists_are_read_like_the_kernel_writes_them() =>
        Assert.Equal([0, 1, 2, 3, 8, 10, 11], PerfEvents.CpuList("0-3,8,10-11\n"));
}
