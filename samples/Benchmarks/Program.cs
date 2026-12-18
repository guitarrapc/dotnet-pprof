using System.Text;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Running;
using DotNetPprof.BenchmarkDotNet;

// Go:   go test -bench . -cpuprofile cpu.out -memprofile mem.out
// .NET: dotnet run -c Release -- --filter *   (profiles go to BenchmarkDotNet.Artifacts/pprof/)
BenchmarkSwitcher.FromAssembly(typeof(StringBuild).Assembly).Run(args);

[PprofDiagnoser(Allocs = true)]
[MemoryDiagnoser]
[ShortRunJob]
public class StringBuild
{
    [Params(1000)]
    public int N;

    [Benchmark(Baseline = true)]
    public string Concat()
    {
        var s = "";
        for (var i = 0; i < N; i++) s += Piece(i);
        return s;
    }

    [Benchmark]
    public string Builder()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < N; i++) sb.Append(Piece(i));
        return sb.ToString();
    }

    private static string Piece(int i) => i.ToString("D4");
}
