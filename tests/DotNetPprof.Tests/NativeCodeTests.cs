using System.Diagnostics;
using DotNetPprof.Native.Symbols;

namespace DotNetPprof.Tests;

/// <summary>NativeCode is process-wide: these tests run one at a time, apart from the others.</summary>
[CollectionDefinition(nameof(NativeCodeState), DisableParallelization = true)]
public class NativeCodeState;

[Collection(nameof(NativeCodeState))]
public class NativeCodeTests
{
    private static string? NameAt(ulong address, int epoch)
    {
        var table = new RegisteredCode(NativeCode.Snapshot());
        return table.TryFind(address, epoch, out var name, out _) ? name : null;
    }

    private static int EpochNow()
    {
        var starts = new List<long>();
        NativeCode.EpochStarts(starts);
        return NativeCode.EpochAt(starts, Stopwatch.GetTimestamp());
    }

    [Fact]
    public void Without_a_recording_a_reuse_replaces_the_name()
    {
        NativeCode.Clear();
        NativeCode.Register(0x10000, 64, "A");
        NativeCode.Register(0x10000, 64, "B");
        Assert.Equal("B", NameAt(0x10010, NativeCode.LatestEpoch));
        NativeCode.Clear();
        Assert.Null(NameAt(0x10010, NativeCode.LatestEpoch));
    }

    [Fact]
    public void While_recording_each_epoch_keeps_its_name()
    {
        NativeCode.Clear();
        NativeCode.Retain();
        try
        {
            NativeCode.Register(0x20000, 64, "A");
            NativeCode.Register(0x20100, 64, "neighbour"); // no overlap: no new epoch
            var before = EpochNow();
            NativeCode.Register(0x20020, 64, "B"); // overlaps A from the middle
            var after = EpochNow();
            Assert.Equal(before + 1, after);

            Assert.Equal("A", NameAt(0x20010, before));
            Assert.Equal("A", NameAt(0x20030, before));
            Assert.Null(NameAt(0x20010, after)); // A is gone, B starts at 0x20020
            Assert.Equal("B", NameAt(0x20030, after));
            Assert.Equal("neighbour", NameAt(0x20110, before));
            Assert.Equal("neighbour", NameAt(0x20110, after));
            Assert.Equal("B", NameAt(0x20030, NativeCode.LatestEpoch));

            NativeCode.Clear(); // a code cache flush
            var flushed = EpochNow();
            Assert.Null(NameAt(0x20030, flushed));
            Assert.Equal("B", NameAt(0x20030, after));
            NativeCode.Register(0x20000, 0x200, "C"); // over everything
            Assert.Equal("C", NameAt(0x20110, NativeCode.LatestEpoch));
            Assert.Equal("neighbour", NameAt(0x20110, before));
        }
        finally
        {
            NativeCode.Release();
        }
        // No recording: the replaced registrations are dropped, the live one stays.
        Assert.Equal(["C"], NativeCode.Snapshot().Select(r => r.Name));
        Assert.Equal("C", NameAt(0x20110, NativeCode.LatestEpoch));
        NativeCode.Clear();
    }

    [Fact]
    public void A_region_over_several_pages_is_found_from_any_page()
    {
        NativeCode.Clear();
        NativeCode.Retain();
        try
        {
            NativeCode.Register(0x30000, 0x3000, "big");
            var before = EpochNow();
            NativeCode.Register(0x32ff0, 0x20, "small"); // overlaps the last page of big only
            Assert.Equal("big", NameAt(0x30010, before));
            Assert.Null(NameAt(0x30010, EpochNow()));
            Assert.Equal("small", NameAt(0x33000, EpochNow()));
        }
        finally
        {
            NativeCode.Release();
            NativeCode.Clear();
        }
    }

    [Fact]
    public void Epoch_at_a_time()
    {
        List<long> starts = [100, 200, 300];
        Assert.Equal(0, NativeCode.EpochAt(starts, 50));
        Assert.Equal(1, NativeCode.EpochAt(starts, 100));
        Assert.Equal(1, NativeCode.EpochAt(starts, 199));
        Assert.Equal(2, NativeCode.EpochAt(starts, 250));
        Assert.Equal(3, NativeCode.EpochAt(starts, 1000));
        Assert.Equal(0, NativeCode.EpochAt([], 1000));
    }

    [Fact]
    public void Register_checks_its_arguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeCode.Register(0x1000, 0, "x"));
        Assert.Throws<ArgumentNullException>(() => NativeCode.Register(0x1000, 1, null!));
    }
}
