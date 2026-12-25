// What a cpu recording costs the app: its throughput under load, and the response times of a web app.
//
//   ImpactCheck load <threads per core> <seconds per window> <rounds>
//       Threads that hash, allocate (GCs), serialize and take a lock, as many as cores times the first argument. Windows
//       without a recording, with the OS sampler and with the runtime's sampler take turns; the work done in each is counted.
//   ImpactCheck web <share of the highest rate, in percent> <seconds per window> <rounds>
//       A Kestrel app in this process and a client in a second one, which sends requests at a fixed rate (a share of the
//       rate that the app can take) and measures each response time from the moment the request was due.
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DotNetPprof;

// Modes: none, runtime, os (1000 looks a second), os100 and so on (TEMPORARY: that many looks a second, macOS only).
string[] modes = Environment.GetEnvironmentVariable("MODES")?.Split(',') ?? ["none", "os", "runtime"];
var dir = Directory.CreateTempSubdirectory("impact-").FullName;

switch (args.FirstOrDefault())
{
    case "load": return Load(double.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
    case "web": return await Web(double.Parse(args[1]), int.Parse(args[2]), int.Parse(args[3]));
    case "client": return await Client(args[1], double.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]));
    default: Console.Error.WriteLine("usage: ImpactCheck load <threads per core> <seconds> <rounds> | web <percent> <seconds> <rounds>"); return 64;
}

IDisposable? Record(string mode)
{
    if (mode == "none") return null;
    Environment.SetEnvironmentVariable("DPP_MAC_PERIOD_US", mode.StartsWith("os") && mode.Length > 2 ? $"{1_000_000 / int.Parse(mode[2..])}" : null);
    return new Recording(Pprof.Start(new()
    {
        Cpu = Path.Combine(dir, $"{mode}-{Guid.NewGuid():N}.cpu.pb.gz"),
        CpuSampler = mode.StartsWith("os") ? CpuSampler.Os : CpuSampler.Runtime,
    }));
}

int Load(double perCore, int seconds, int rounds)
{
    string[] kinds = ["hash", "allocate", "json", "lock"];
    var count = Math.Max(kinds.Length, (int)(Environment.ProcessorCount * perCore));
    var steps = new long[count * 16];
    var stop = false;
    var gate = new Lock();
    var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
    {
        var bytes = new byte[4096];
        var keep = new byte[64][];
        var item = Enumerable.Range(0, 100).Select(n => new Item(n, $"name {n}", n * 1.5)).ToArray();
        for (var n = 0; !Volatile.Read(ref stop); n++)
        {
            switch (kinds[i % kinds.Length])
            {
                case "hash": SHA256.HashData(bytes); break;
                case "allocate": for (var k = 0; k < 40; k++) keep[(n + k) % keep.Length] = new byte[1024 + 4096 * (k % 8)]; break;
                case "json": JsonSerializer.Deserialize<Item[]>(JsonSerializer.Serialize(item)); break;
                default: lock (gate) SHA256.HashData(bytes.AsSpan(0, 256)); SHA256.HashData(bytes); break;
            }
            Interlocked.Increment(ref steps[i * 16]);
        }
    }) { IsBackground = true }).ToArray();
    foreach (var t in threads) t.Start();
    Thread.Sleep(3000);
    Console.WriteLine($"load: {count} threads on {Environment.ProcessorCount} cores, {rounds} rounds of {seconds} s per mode ({string.Join(", ", modes)}), server GC {System.Runtime.GCSettings.IsServerGC}");
    var rates = new Dictionary<(string Mode, string Kind), List<double>>();
    for (var round = -1; round < rounds; round++)
        foreach (var mode in modes.OrderBy(m => (Array.IndexOf(modes, m) + round + modes.Length) % modes.Length)) // a different one first each round
        {
            using var recording = Record(mode);
            Thread.Sleep(500);
            var before = steps.ToArray();
            int gcs = GC.CollectionCount(0), gen2 = GC.CollectionCount(2);
            var clock = Stopwatch.StartNew();
            Thread.Sleep(seconds * 1000);
            var elapsed = clock.Elapsed.TotalSeconds;
            if (round < 0) continue; // the first round is not counted: the JIT and the recording's own first start
            for (var k = 0; k < kinds.Length; k++)
            {
                var done = Enumerable.Range(0, count).Where(i => i % kinds.Length == k).Sum(i => Interlocked.Read(ref steps[i * 16]) - before[i * 16]);
                Add(rates, (mode, kinds[k]), done / elapsed);
            }
            Add(rates, (mode, "GCs"), (GC.CollectionCount(0) - gcs) / elapsed);
            Add(rates, (mode, "gen2 GCs"), (GC.CollectionCount(2) - gen2) / elapsed);
        }
    Volatile.Write(ref stop, true);
    Console.WriteLine($"{"steps a second",-16}{"none",12}" + string.Concat(modes.Where(m => m != "none").Select(m => $"{m,12}{"ratio",7}{"(each round)",0}")));
    foreach (var kind in kinds.Append("GCs").Append("gen2 GCs"))
    {
        var none = rates[("none", kind)];
        var line = $"{kind,-16}{Median(none),12:0.0}";
        foreach (var mode in modes.Where(m => m != "none"))
        {
            var each = rates[(mode, kind)].Zip(none, (a, b) => b == 0 ? 0 : a / b).ToArray();
            line += $"{Median(rates[(mode, kind)]),12:0.0}{Median(each),7:0.000} ({string.Join(' ', each.Select(r => r.ToString("0.00")))})";
        }
        Console.WriteLine(line);
    }
    return 0;
}

async Task<int> Web(double percent, int seconds, int rounds)
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    var app = builder.Build();
    IDisposable? recording = null;
    app.MapGet("/work", (int n) =>
    {
        // What a small API does: parse, compute, sort, serialize.
        var items = Enumerable.Range(0, 200).Select(i => new Item(i, $"name {(i * 7919 + n) % 1000}", i * 1.5)).OrderBy(i => i.Name).ToArray();
        var json = JsonSerializer.Serialize(items);
        return Results.Text(Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(json))));
    });
    app.MapGet("/mode", (string mode) => { recording?.Dispose(); recording = Record(mode); return "ok"; });
    await app.StartAsync();
    var url = app.Urls.First();
    Console.WriteLine($"web: {url}, {Environment.ProcessorCount} cores, server GC {System.Runtime.GCSettings.IsServerGC}, modes {string.Join(", ", modes)}");
    var client = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, [Environment.GetCommandLineArgs()[0], "client", url, $"{percent}", $"{seconds}", $"{rounds}"])
    { Environment = { ["MODES"] = string.Join(',', modes) } })!;
    await client.WaitForExitAsync();
    recording?.Dispose();
    await app.StopAsync();
    return client.ExitCode;
}

async Task<int> Client(string url, double percent, int seconds, int rounds)
{
    const int Connections = 32;
    using var http = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = Connections }) { BaseAddress = new Uri(url) };
    // The rate that the app can take: every connection sends its next request as soon as the answer is there.
    for (var warm = 0; warm < 2; warm++)
    {
        var end = Stopwatch.GetTimestamp() + (warm == 0 ? 3 : 5) * Stopwatch.Frequency;
        var done = 0L;
        var clock = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, Connections).Select(async c =>
        {
            for (var n = 0; Stopwatch.GetTimestamp() < end; n++) { await http.GetStringAsync($"/work?n={c * 1000 + n}"); Interlocked.Increment(ref done); }
        }));
        if (warm == 1) { Highest = done / clock.Elapsed.TotalSeconds; }
    }
    var rate = Highest * percent / 100;
    Console.WriteLine($"the app takes {Highest:0} requests a second; sending {rate:0} a second ({percent} %) over {Connections} connections, {rounds} rounds of {seconds} s per mode");
    var all = new Dictionary<(string Mode, string What), List<double>>();
    for (var round = -1; round < rounds; round++)
        foreach (var mode in modes.OrderBy(m => (Array.IndexOf(modes, m) + round + modes.Length) % modes.Length))
        {
            await http.GetStringAsync($"/mode?mode={mode}");
            await Task.Delay(500);
            var times = new List<double>[Connections];
            var start = Stopwatch.GetTimestamp();
            var interval = Connections / rate; // seconds between two requests of one connection
            var late = 0L;
            await Task.WhenAll(Enumerable.Range(0, Connections).Select(async c =>
            {
                var mine = times[c] = new List<double>();
                for (var n = 0; ; n++)
                {
                    var due = start + (long)((n + (double)c / Connections) * interval * Stopwatch.Frequency);
                    if (due > start + seconds * Stopwatch.Frequency) break;
                    var wait = Stopwatch.GetElapsedTime(Stopwatch.GetTimestamp(), due);
                    if (wait > TimeSpan.FromMilliseconds(1)) await Task.Delay(wait); else if (wait < TimeSpan.FromMilliseconds(-1)) Interlocked.Increment(ref late);
                    await http.GetStringAsync($"/work?n={c * 1000 + n}");
                    mine.Add(Stopwatch.GetElapsedTime(due).TotalMilliseconds); // from the moment it was due: a slow answer delays the next ones
                }
            }));
            if (round < 0) continue;
            var sorted = times.SelectMany(t => t).Order().ToArray();
            double At(double q) => sorted[Math.Min(sorted.Length - 1, (int)(q * sorted.Length))];
            foreach (var (what, value) in new[] { ("p50", At(0.5)), ("p90", At(0.9)), ("p99", At(0.99)), ("p99.9", At(0.999)), ("max", sorted[^1]), ("requests/s", sorted.Length / (double)seconds), ("sent late %", 100.0 * late / sorted.Length) })
                Add(all, (mode, what), value);
        }
    await http.GetStringAsync("/mode?mode=none");
    Console.WriteLine($"{"response, ms",-14}" + string.Concat(modes.Select(m => $"{m + " (median of rounds; each)",-64}")));
    foreach (var what in new[] { "p50", "p90", "p99", "p99.9", "max", "requests/s", "sent late %" })
        Console.WriteLine($"{what,-14}" + string.Concat(modes.Select(m => $"{$"{Median(all[(m, what)]):0.00}  ({string.Join(' ', all[(m, what)].Select(v => v.ToString(what == "requests/s" ? "0" : "0.0")))})",-64}")));
    return 0;
}

static void Add<TKey>(Dictionary<TKey, List<double>> all, TKey key, double value) where TKey : notnull
{
    if (!all.TryGetValue(key, out var list)) all[key] = list = [];
    list.Add(value);
}

static double Median(IEnumerable<double> values) { var v = values.Order().ToArray(); return v.Length == 0 ? 0 : v[v.Length / 2]; }

sealed class Recording(dynamic session) : IDisposable
{
    public void Dispose() => session.Stop();
}

record Item(int Id, string Name, double Value);

partial class Program { static double Highest; }
