using System.Text.RegularExpressions;
using DotNetPprof;

// Two typical problems, each with a slow (or leaking) version and a fixed one.
// The walkthrough is in docs/examples.md.
//
//   dotnet run -c Release -- slow          # find the error codes in 200,000 log lines
//   dotnet run -c Release -- slow --fixed
//   dotnet run -c Release -- leak          # run 20,000 jobs, watch the heap grow
//   dotnet run -c Release -- leak --fixed
var scenario = args.FirstOrDefault() ?? "slow";
var isFixed = args.Contains("--fixed");
var name = $"{scenario}{(isFixed ? "-fixed" : "")}";

using (Pprof.Start(new() { Cpu = $"out/{name}.cpu.pb.gz", Allocs = $"out/{name}.allocs.pb.gz", Heap = $"out/{name}.heap.pb.gz" }))
{
    var started = Environment.TickCount64;
    switch (scenario)
    {
        case "slow":
            var lines = LogFile.Generate(200_000);
            ICollection<string> codes = isFixed ? LogAnalyzerFixed.UniqueErrorCodes(lines) : LogAnalyzer.UniqueErrorCodes(lines);
            Console.WriteLine($"{codes.Count} unique error codes in {lines.Length:N0} lines");
            break;
        case "leak":
            JobRunner.Run(20_000, isFixed);
            break;
        default:
            Console.Error.WriteLine("usage: TuningConsole slow|leak [--fixed]");
            return 1;
    }
    Console.WriteLine($"{name}: {Environment.TickCount64 - started} ms");
}
Console.WriteLine($"profiles: out/{name}.cpu.pb.gz, out/{name}.allocs.pb.gz, out/{name}.heap.pb.gz");
return 0;

static class LogFile
{
    public static string[] Generate(int count)
    {
        var random = new Random(42);
        return Enumerable.Range(0, count)
            .Select(i => $"2026-12-18T10:{i / 60 % 60:00}:{i % 60:00}Z ERROR [E{random.Next(5_000):0000}] request failed (user={random.Next(1000)})")
            .ToArray();
    }
}

// Slow: a new Regex for every line, and a List used as a set.
static class LogAnalyzer
{
    public static List<string> UniqueErrorCodes(string[] lines)
    {
        var codes = new List<string>();
        foreach (var line in lines)
        {
            var match = new Regex(@"\[(E\d+)\]").Match(line);
            if (match.Success && !codes.Contains(match.Groups[1].Value))
                codes.Add(match.Groups[1].Value);
        }
        return codes;
    }
}

// Fixed: the Regex is built once (at compile time), and a HashSet does the de-duplication.
static partial class LogAnalyzerFixed
{
    [GeneratedRegex(@"\[(E\d+)\]")]
    private static partial Regex ErrorCode();

    public static HashSet<string> UniqueErrorCodes(string[] lines)
    {
        var codes = new HashSet<string>();
        foreach (var line in lines)
        {
            var match = ErrorCode().Match(line);
            if (match.Success)
                codes.Add(match.Groups[1].Value);
        }
        return codes;
    }
}

// A static event that lives as long as the process.
static class Settings
{
    public static event Action? Changed;
    public static void Reload() => Changed?.Invoke();
}

// Leak: every job subscribes to Settings.Changed and never unsubscribes,
// so the event keeps every job (and its 16 KB buffer) alive.
sealed class Job : IDisposable
{
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly bool _unsubscribeOnDispose;

    public Job(bool unsubscribeOnDispose)
    {
        _unsubscribeOnDispose = unsubscribeOnDispose;
        Settings.Changed += OnSettingsChanged;
    }

    public int Run(int seed)
    {
        Random.Shared.NextBytes(_buffer.AsSpan(0, 256));
        return _buffer[seed % 256];
    }

    private void OnSettingsChanged() { }

    // Fixed: unsubscribe when the job is done.
    public void Dispose()
    {
        if (_unsubscribeOnDispose)
            Settings.Changed -= OnSettingsChanged;
    }
}

static class JobRunner
{
    public static void Run(int jobs, bool isFixed)
    {
        long sum = 0;
        for (var i = 1; i <= jobs; i++)
        {
            using var job = new Job(unsubscribeOnDispose: isFixed);
            sum += job.Run(i);
            if (i % 5_000 == 0)
                Console.WriteLine($"jobs={i,6:N0}  heap={GC.GetTotalMemory(forceFullCollection: true) / 1024 / 1024,4} MB");
        }
        Settings.Reload();
        GC.KeepAlive(sum);
    }
}
