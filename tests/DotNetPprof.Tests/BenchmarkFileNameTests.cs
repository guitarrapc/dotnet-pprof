using DotNetPprof.BenchmarkDotNet;
using Case = DotNetPprof.BenchmarkDotNet.BenchmarkFileNames.Case;

namespace DotNetPprof.Tests;

/// <summary>PprofDiagnoser's file names: short where they are unique, never shared by two benchmarks.</summary>
public sealed class BenchmarkFileNameTests
{
    [Fact]
    public void UniqueNamesStayShort()
    {
        var names = BenchmarkFileNames.Assign(new Case[] {
            new Case("SearchBenchmark.Search", "Job-A", "V1.SearchBenchmark.Search()@Job-A"),
            new Case("SearchBenchmark.Insert", "Job-A", "V1.SearchBenchmark.Insert()@Job-A"),
        }, []);
        Assert.Equal(["SearchBenchmark.Search", "SearchBenchmark.Insert"], names);
    }

    [Fact]
    public void JobsComparedGetTheJob()
    {
        var names = BenchmarkFileNames.Assign(new Case[] {
            new Case("SearchBenchmark.Search", ".NET 9.0", "V1.SearchBenchmark.Search()@.NET 9.0"),
            new Case("SearchBenchmark.Search", ".NET 10.0", "V1.SearchBenchmark.Search()@.NET 10.0"),
        }, []);
        Assert.Equal(["SearchBenchmark.Search-.NET 9.0", "SearchBenchmark.Search-.NET 10.0"], names);
    }

    [Fact]
    public void SameClassNameInTwoNamespacesGetsAHash()
    {
        Case[] cases = [
            new("SearchBenchmark.Search", "Job-A", "Version1.SearchBenchmark.Search()@Job-A"),
            new("SearchBenchmark.Search", "Job-A", "Version2.SearchBenchmark.Search()@Job-A"),
        ];
        var names = BenchmarkFileNames.Assign(cases, []);
        Assert.NotEqual(names[0], names[1], StringComparer.OrdinalIgnoreCase);
        Assert.All(names, n => Assert.Matches(@"^SearchBenchmark\.Search-[0-9a-f]{8}$", n));
        Assert.Equal(names, BenchmarkFileNames.Assign(cases, [])); // stable: the same name on every run, for -diff_base
    }

    [Fact]
    public void NamesEqualAfterReplacingInvalidCharactersGetAHash()
    {
        var invalid = Path.GetInvalidFileNameChars().First(c => c != '\0');
        var names = BenchmarkFileNames.Assign(new Case[] {
            new Case($"B.Run-x{invalid}y", "Job-A", $"N.B.Run(x{invalid}y)@Job-A"),
            new Case("B.Run-x_y", "Job-A", "N.B.Run(x_y)@Job-A"),
        }, []);
        Assert.NotEqual(names[0], names[1], StringComparer.OrdinalIgnoreCase);
        Assert.All(names, n => Assert.DoesNotContain(invalid, n));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseGetAHash()
    {
        var names = BenchmarkFileNames.Assign(new Case[] {
            new Case("B.Run", "Job-A", "N.B.Run()@Job-A"),
            new Case("b.Run", "Job-A", "N.b.Run()@Job-A"),
        }, []);
        Assert.NotEqual(names[0], names[1], StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void LaterRunOfAnotherClassWithTheSameNameGetsAHash()
    {
        // BenchmarkRunner.Run(typeof(Version1.SearchBenchmark), typeof(Version2.SearchBenchmark)): two runs, one folder.
        var taken = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var first = BenchmarkFileNames.Assign([new Case("SearchBenchmark.Search", "Job-A", "Version1.SearchBenchmark.Search()@Job-A")], taken);
        var second = BenchmarkFileNames.Assign([new Case("SearchBenchmark.Search", "Job-A", "Version2.SearchBenchmark.Search()@Job-A")], taken);
        Assert.Equal("SearchBenchmark.Search", first.Single());
        Assert.Matches(@"^SearchBenchmark\.Search-[0-9a-f]{8}$", second.Single());
        // The same benchmark run again in this process keeps its name.
        Assert.Equal(first, BenchmarkFileNames.Assign([new Case("SearchBenchmark.Search", "Job-A", "Version1.SearchBenchmark.Search()@Job-A")], taken));
    }
}
