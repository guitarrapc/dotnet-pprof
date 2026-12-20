using System.IO.Compression;
using DotNetPprof.Proto;
using Perftools.Profiles;

namespace DotNetPprof.Tests;

/// <summary>
/// What ProfileBuilder writes, read back with the protoc-generated classes of pprof's own profile.proto:
/// an independent decoder, so a wrong field number, wire type or length prefix fails here.
/// </summary>
public class ProtoTests
{
    private static Profile Decode(ProfileBuilder b)
    {
        using var gz = new GZipStream(new MemoryStream(b.ToGzipBytes()), CompressionMode.Decompress);
        return Profile.Parser.ParseFrom(gz);
    }

    private static string Str(Profile p, long index) => p.StringTable[(int)index];

    [Fact]
    public void Header_fields_round_trip()
    {
        var start = new DateTimeOffset(2026, 12, 19, 1, 2, 3, TimeSpan.Zero);
        var b = new ProfileBuilder()
            .AddSampleType("samples", "count")
            .AddSampleType("cpu", "nanoseconds")
            .SetPeriod("cpu", "nanoseconds", 1_000_000)
            .SetTime(start, TimeSpan.FromSeconds(2.5))
            .AddComment("first")
            .AddComment("ユニコード ✓");
        var p = Decode(b);

        Assert.Equal("", p.StringTable[0]);
        Assert.Equal(["samples", "cpu"], p.SampleType.Select(t => Str(p, t.Type)));
        Assert.Equal(["count", "nanoseconds"], p.SampleType.Select(t => Str(p, t.Unit)));
        Assert.Equal("cpu", Str(p, p.PeriodType.Type));
        Assert.Equal(1_000_000, p.Period);
        Assert.Equal(start.ToUnixTimeMilliseconds() * 1_000_000, p.TimeNanos);
        Assert.Equal(2_500_000_000, p.DurationNanos);
        Assert.Equal(["first", "ユニコード ✓"], p.Comment.Select(c => Str(p, c)));
    }

    [Fact]
    public void A_reused_stack_array_does_not_change_earlier_samples()
    {
        var b = new ProfileBuilder().AddSampleType("samples", "count");
        var first = b.Location("First");
        var second = b.Location("Second");
        ulong[] stack = [first];
        b.AddSample(stack, [1]);
        stack[0] = second; // the caller reuses its array
        b.AddSample(stack, [2]);
        stack[0] = first;
        b.AddSample(stack, [4]); // merges with the first sample, found by its own copy of the stack

        var p = Decode(b);
        Assert.Equal([((ulong)first, 5L), ((ulong)second, 2L)], p.Sample.Select(s => (s.LocationId.Single(), s.Value.Single())));
    }

    [Fact]
    public void Samples_locations_and_functions_link_up()
    {
        var b = new ProfileBuilder().AddSampleType("samples", "count").AddSampleType("cpu", "nanoseconds");
        var leaf = b.Location("App.Leaf", "/src/App.cs", 42, systemName: "App.Leaf(int32)");
        var root = b.Location("App.Main", "/src/App.cs", 7, inlined: ("App.Inlined", "/src/Lib.cs"));
        b.AddSample([leaf, root], [3, 3_000_000], [("thread", null, 12), ("thread_name", "worker", 0)]);
        // The same stack and labels again: merged into one sample.
        b.AddSample([leaf, root], [2, 2_000_000], [("thread", null, 12), ("thread_name", "worker", 0)]);
        // Other labels: a sample of its own. Large and negative values need multi-byte varints.
        b.AddSample([root], [1, -5], [("thread", null, 13)]);
        b.AddSample([root], [1, long.MaxValue - 10], [("thread", null, 14)]);

        var p = Decode(b);
        Assert.Equal(3, p.Sample.Count);

        var merged = p.Sample[0];
        Assert.Equal([5L, 5_000_000L], merged.Value);
        Assert.Equal([leaf, root], merged.LocationId);
        Assert.Equal(12, merged.Label.Single(l => Str(p, l.Key) == "thread").Num);
        Assert.Equal("worker", Str(p, merged.Label.Single(l => Str(p, l.Key) == "thread_name").Str));
        Assert.Equal([1L, -5L], p.Sample[1].Value);
        Assert.Equal(long.MaxValue - 10, p.Sample[2].Value[1]);

        var locations = p.Location.ToDictionary(l => l.Id);
        var functions = p.Function.ToDictionary(f => f.Id);
        var leafLine = locations[leaf].Line.Single();
        Assert.Equal(42, leafLine.Line_);
        Assert.Equal("App.Leaf", Str(p, functions[leafLine.FunctionId].Name));
        Assert.Equal("App.Leaf(int32)", Str(p, functions[leafLine.FunctionId].SystemName));
        Assert.Equal("/src/App.cs", Str(p, functions[leafLine.FunctionId].Filename));

        // An inlined method is the first line of its location (pprof: the innermost first), without a line number.
        var rootLines = locations[root].Line;
        Assert.Equal(2, rootLines.Count);
        Assert.Equal("App.Inlined", Str(p, functions[rootLines[0].FunctionId].Name));
        Assert.Equal(0, rootLines[0].Line_);
        Assert.Equal("App.Main", Str(p, functions[rootLines[1].FunctionId].Name));
        Assert.Equal(7, rootLines[1].Line_);

        // Ids are unique and every reference resolves.
        Assert.Equal(p.Location.Count, locations.Count);
        Assert.All(p.Sample.SelectMany(s => s.LocationId), id => Assert.True(locations.ContainsKey(id)));
        Assert.All(p.Location.SelectMany(l => l.Line), l => Assert.True(functions.ContainsKey(l.FunctionId)));
    }

    [Fact]
    public void Address_locations_keep_address_and_mapping()
    {
        var b = new ProfileBuilder().AddSampleType("samples", "count");
        var exe = b.AddMapping(0x400000, 0x500000, 0x1000, "/app/exe", "abcdef01");
        var memfd = b.AddMapping(0x7f0000000000, 0x7f0000010000, 0, "/memfd:bbjit (deleted)", null);
        var a = b.AddressLocation(exe, 0x401234, "Ns.Type.Method", "Ns_Type__Method", "/app/exe");
        var c = b.AddressLocation(memfd, 0x7f0000000040, "[memfd:bbjit]", "[memfd:bbjit]", "");
        var d = b.AddressLocation(0, 0xdead, "0xdead", "0xdead", "");
        b.AddSample([c, a, d], [1]);

        var p = Decode(b);
        Assert.Equal(2, p.Mapping.Count);
        var m = p.Mapping.Single(x => x.Id == exe);
        Assert.Equal((0x400000UL, 0x500000UL, 0x1000UL), (m.MemoryStart, m.MemoryLimit, m.FileOffset));
        Assert.Equal("/app/exe", Str(p, m.Filename));
        Assert.Equal("abcdef01", Str(p, m.BuildId));
        Assert.Equal(0, p.Mapping.Single(x => x.Id == memfd).BuildId);

        var locations = p.Location.ToDictionary(l => l.Id);
        Assert.Equal((0x401234UL, exe), (locations[a].Address, locations[a].MappingId));
        Assert.Equal((0x7f0000000040UL, memfd), (locations[c].Address, locations[c].MappingId));
        Assert.Equal(0UL, locations[d].MappingId);
    }

    [Fact]
    public void Long_strings_and_many_samples_have_correct_length_prefixes()
    {
        // Length prefixes of 1, 2 and 3 bytes (127 / 16383 boundaries) in strings and nested messages.
        var b = new ProfileBuilder().AddSampleType("samples", "count");
        var names = new[] { 1, 127, 128, 16383, 16384, 70_000 }.Select(n => new string('x', n - 1) + "y").ToArray();
        var ids = names.Select(n => b.Location(n)).ToArray();
        var stack = Enumerable.Range(0, 3000).Select(i => ids[i % ids.Length]).ToArray(); // a deep stack: a long packed field
        b.AddSample(stack, [1]);
        foreach (var id in ids) b.AddSample([id], [2]);

        var p = Decode(b);
        Assert.Equal(stack, p.Sample[0].LocationId);
        var functions = p.Function.ToDictionary(f => f.Id);
        var byLocation = p.Location.ToDictionary(l => l.Id, l => Str(p, functions[l.Line[0].FunctionId].Name));
        Assert.Equal(names, ids.Select(id => byLocation[id]));
    }
}
