using System.Security.Cryptography;
using System.Text;

namespace DotNetPprof.BenchmarkDotNet;

/// <summary>
/// The file names of the benchmarks of one run: <c>Type.Method[-params]</c> as long as that is unique, so the usual
/// name stays short and readable. Where it is not, the job is added (several jobs or runtimes compared), and where
/// that is not enough either (the same class name in two namespaces, names that differ only in characters a file name
/// cannot hold, or only in case), a short hash of the full identity. One profile never overwrites another's.
/// BenchmarkDotNet runs each class as a run of its own (BenchmarkRunner.Run with several types, BenchmarkSwitcher), all
/// into one artifacts folder, so the names already taken in this process count too: the first benchmark keeps the
/// short name, a later one with another identity gets the hash.
/// </summary>
internal static class BenchmarkFileNames
{
    /// <param name="BaseName"><c>Type.Method[-params]</c>, before the characters a file name cannot hold are replaced.</param>
    /// <param name="Job">The job's id.</param>
    /// <param name="Identity">What tells this benchmark apart from every other one of the run (full type name, ...).</param>
    internal readonly record struct Case(string BaseName, string Job, string Identity);

    // The names taken in this process, by any run, and the benchmark that has each.
    private static readonly Dictionary<string, string> Taken = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One file name per case, in the same order, unique also against the earlier runs of this process.</summary>
    public static string[] Assign(IReadOnlyList<Case> cases)
    {
        lock (Taken) return Assign(cases, Taken);
    }

    /// <summary><see cref="Assign(IReadOnlyList{Case})"/> against the names in <paramref name="taken"/>, which it adds to.</summary>
    internal static string[] Assign(IReadOnlyList<Case> cases, Dictionary<string, string> taken)
    {
        // Case-insensitive: two names that differ only in case are one file on Windows and macOS.
        var comparer = StringComparer.OrdinalIgnoreCase;
        var withJob = cases.GroupBy(c => c.BaseName, comparer)
            .Where(g => g.Select(c => c.Job).Distinct().Count() > 1)
            .SelectMany(g => g)
            .ToHashSet();
        var names = cases.Select(c => Sanitize(withJob.Contains(c) ? c.BaseName + "-" + c.Job : c.BaseName)).ToArray();
        var shared = names.GroupBy(n => n, comparer).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(comparer);
        for (var i = 0; i < names.Length; i++)
            if (shared.Contains(names[i]) || (taken.TryGetValue(names[i], out var owner) && owner != cases[i].Identity))
                names[i] += "-" + Hash(cases[i].Identity);
        for (var i = 0; i < names.Length; i++) taken[names[i]] = cases[i].Identity;
        return names;
    }

    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    // Stable across runs and machines, so the same benchmark gets the same file name each time (-diff_base).
    private static string Hash(string identity) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 4));
}
