using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using DotNetPprof;

// Find, fix and check with pprof, one step at a time. The walkthrough is in docs/examples.md.
//
//   dotnet run -c Release -- slow v0   # find the error codes in 200,000 log lines: first, careless version
//   dotnet run -c Release -- slow v1   # fix 1
//   dotnet run -c Release -- slow v2   # fix 2 (final)
//   dotnet run -c Release -- leak v0   # run 20,000 jobs: the heap grows
//   dotnet run -c Release -- leak v1   # fixed
var scenario = args.ElementAtOrDefault(0) ?? "slow";
var version = args.ElementAtOrDefault(1) ?? "v0";
var name = $"{scenario}-{version}";

using (Pprof.Start(new() { Cpu = $"out/{name}.cpu.pb.gz", Allocs = $"out/{name}.allocs.pb.gz", Heap = $"out/{name}.heap.pb.gz" }))
{
    var started = Environment.TickCount64;
    switch (scenario)
    {
        case "slow":
            var lines = LogFile.Generate(200_000);
            var count = version switch
            {
                "v0" => LogAnalyzerV0.UniqueErrorCodes(lines).Count,
                "v1" => LogAnalyzerV1.UniqueErrorCodes(lines).Count,
                _ => LogAnalyzerV2.UniqueErrorCodes(lines).Count,
            };
            Console.WriteLine($"{count} unique error codes in {lines.Length:N0} lines");
            break;
        case "leak":
            JobRunner.Run(20_000, unsubscribe: version != "v0");
            break;
        default:
            Console.Error.WriteLine("usage: TuningConsole slow|leak v0|v1|v2");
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

// v0: the first, careless version.
static class LogAnalyzerV0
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

// v1: pprof showed most of the time on the codes.Contains line (a linear search), so use a HashSet.
static class LogAnalyzerV1
{
    public static HashSet<string> UniqueErrorCodes(string[] lines)
    {
        var codes = new HashSet<string>();
        foreach (var line in lines)
        {
            var match = new Regex(@"\[(E\d+)\]").Match(line);
            if (match.Success)
                codes.Add(match.Groups[1].Value);
        }
        return codes;
    }
}

// v2 (final): pprof then showed the new Regex line (parse and build per line), so build it once.
static partial class LogAnalyzerV2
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

sealed class Job : IDisposable
{
    private readonly byte[] _buffer = new byte[16 * 1024];
    private readonly bool _unsubscribe;

    [MethodImpl(MethodImplOptions.NoInlining)] // keep it as its own frame in profiles, see docs/examples.md
    public Job(bool unsubscribe)
    {
        _unsubscribe = unsubscribe;
        // v0: subscribes and never unsubscribes, so the static event keeps every job (and its buffer) alive.
        Settings.Changed += OnSettingsChanged;
    }

    public int Run(int seed)
    {
        Random.Shared.NextBytes(_buffer.AsSpan(0, 256));
        return _buffer[seed % 256];
    }

    private void OnSettingsChanged() { }

    public void Dispose()
    {
        // v1: pprof's heap profile showed every job buffer still alive, so unsubscribe when the job is done.
        if (_unsubscribe)
            Settings.Changed -= OnSettingsChanged;
    }
}

static class JobRunner
{
    public static void Run(int jobs, bool unsubscribe)
    {
        long sum = 0;
        for (var i = 1; i <= jobs; i++)
        {
            using var job = new Job(unsubscribe);
            sum += job.Run(i);
            if (i % 5_000 == 0)
                Console.WriteLine($"jobs={i,6:N0}  heap={GC.GetTotalMemory(forceFullCollection: true) / 1024 / 1024,4} MB");
        }
        Settings.Reload();
        GC.KeepAlive(sum);
    }
}
