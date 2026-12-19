using DotNetPprof.Proto;

/// <summary>Writes a fixed profile that uses every field the writer knows, to compare the bytes of two writers.</summary>
internal static class EncodeCheck
{
    public static void Write(string path)
    {
        var b = new ProfileBuilder().AddSampleType("samples", "count").AddSampleType("cpu", "nanoseconds").SetPeriod("cpu", "nanoseconds", 1_000_000)
            .AddComment("comment é ü 日本語").SetTime(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000), TimeSpan.FromSeconds(3));
        var map = b.AddMapping(0x400000, 0x800000, 0x1000, "/app/" + new string('x', 300), "abcdef");
        var random = new Random(1);
        var locations = new List<ulong>();
        for (var i = 0; i < 3000; i++)
        {
            locations.Add(i % 3 == 0
                ? b.AddressLocation(map, 0x400000 + (ulong)i * 16, $"Fn{i % 700}", $"Ns.Type::Fn{i % 700}(int32)", "file.cs", i % 50, i % 7 == 0 ? ($"Inl{i}", "inl.cs") : null)
                : b.Location($"M{i % 900}", i % 2 == 0 ? "a.cs" : "", i % 40, i % 5 == 0 ? null : $"Sys{i}", i % 11 == 0 ? ($"I{i % 13}", "") : null));
        }
        for (var i = 0; i < 20000; i++)
        {
            var depth = random.Next(1, 60);
            var stack = Enumerable.Range(0, depth).Select(_ => locations[random.Next(locations.Count)]).ToArray();
            b.AddSample(stack, [random.Next(1, 3), random.NextInt64(1, 1L << 40)],
                i % 4 == 0 ? null : [("thread", null, random.Next(1, 30)), ("thread_name", $"t{random.Next(5)}", 0)]);
        }
        using var file = File.Create(path);
        b.WriteGzip(file);
    }
}
