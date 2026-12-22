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
/// short name, a later one with another identity gets the hash. A name that can be another benchmark's too always has
/// the hash, whichever of them run: two runs of one benchmark each, in two processes, would otherwise share it. That is
/// a name without the whole parameters (BenchmarkDotNet shortens long ones), one of a class whose name another
/// benchmark class has, and one cut because it is longer than a file name can be.
/// </summary>
internal static class BenchmarkFileNames
{
    /// <param name="BaseName"><c>Type.Method[-params]</c>, before the characters a file name cannot hold are replaced.</param>
    /// <param name="Job">The job's id.</param>
    /// <param name="Identity">What tells this benchmark apart from every other one of the run (full type name, whole parameters, ...).</param>
    /// <param name="Ambiguous">The base name alone does not tell the benchmark, whatever else runs.</param>
    internal readonly record struct Case(string BaseName, string Job, string Identity, bool Ambiguous = false);

    // A file name has at most 255 bytes: the rest is for the hash, the kind and the suffix of the temporary file.
    private const int MaxBytes = 200;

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
        // Whatever the identities miss (two parameters that say the same about themselves), each case still has its own:
        // the second one of an identity is that, #2, on every run.
        var seen = new Dictionary<string, int>();
        for (var i = 0; i < names.Length; i++)
        {
            var identity = cases[i].Identity;
            var count = seen[identity] = seen.GetValueOrDefault(identity) + 1;
            if (count > 1) identity += "#" + count;
            var name = Cut(names[i]);
            // The name is checked with its hash too, and the hash made longer: nothing is left to chance.
            for (var bytes = cases[i].Ambiguous || name.Length < names[i].Length || shared.Contains(name) ? 4 : 0; ; bytes = bytes == 0 ? 4 : bytes * 2)
            {
                var candidate = bytes == 0 ? name : name + "-" + Hash(identity, bytes);
                if (taken.TryAdd(candidate, identity) || taken[candidate] == identity)
                {
                    names[i] = candidate;
                    break;
                }
            }
        }
        return names;
    }

    public static string Sanitize(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        // One form for equal text: macOS takes the two forms of an accented letter for one name.
        // By rune: half of a surrogate pair, which Normalize refuses, becomes U+FFFD.
        return string.Concat(name.EnumerateRunes().Select(r => r.IsBmp && invalid.Contains((char)r.Value) ? "_" : r.ToString())).Normalize();
    }

    private static string Cut(string name)
    {
        var (bytes, length) = (0, 0);
        foreach (var rune in name.EnumerateRunes())
        {
            if ((bytes += rune.Utf8SequenceLength) > MaxBytes) return name[..length];
            length += rune.Utf16SequenceLength;
        }
        return name;
    }

    // Stable across runs and machines, so the same benchmark gets the same file name each time (-diff_base).
    private static string Hash(string identity, int bytes) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, Math.Min(bytes, SHA256.HashSizeInBytes)));
}
