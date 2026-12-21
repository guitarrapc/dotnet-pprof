using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DotNetPprof;

namespace Service;

/// <summary>
/// A small web API with the usual kinds of work, profiled through <c>MapPprof</c> as a service would be:
/// <list type="bullet">
/// <item><c>/orders</c>: CPU and allocations (LINQ over a catalog, a JSON response).</item>
/// <item><c>/io</c>: waits for 10 ms like a database call, then a little work: many requests in flight.</item>
/// <item><c>/cache</c>: a shared dictionary behind a lock: some contention.</item>
/// <item><c>/stats</c>: memory, GC and thread counts of the process, for the driver.</item>
/// </list>
/// <c>--idle-threads N</c> adds N threads that only wait, like the pools of a large service: the OS samplers
/// open one perf event per thread and CPU. <c>--no-pprof</c> leaves out <c>MapPprof</c>.
/// </summary>
internal static class Server
{
    public static void Run(string[] args)
    {
        var port = int.Parse(Arg(args, "--port") ?? "5099");
        var idleThreads = int.Parse(Arg(args, "--idle-threads") ?? "0");
        // --no-pprof: the same API without the pprof endpoints, the baseline of what MapPprof costs while nobody profiles.
        var pprof = !args.Contains("--no-pprof");

        var builder = WebApplication.CreateSlimBuilder();
        // Only warnings and errors (a profile that failed), on stderr.
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, ServiceJson.Default));
        var app = builder.Build();
        if (pprof) app.MapPprof();

        var catalog = Catalog.Create(20_000);
        var cache = new Dictionary<int, Quote>();
        var cacheLock = new Lock();

        app.MapGet("/orders", (int? count) => catalog.Orders(count ?? 40));
        app.MapGet("/io", async () =>
        {
            await Task.Delay(10);
            return catalog.Orders(5);
        });
        app.MapGet("/cache", (int key) =>
        {
            lock (cacheLock)
            {
                if (!cache.TryGetValue(key % 512, out var quote))
                    cache[key % 512] = quote = new Quote(key % 512, Catalog.Price(key));
                // A little work while holding the lock, as with a real shared structure.
                return quote with { Price = quote.Price + Catalog.Price(key) % 7 };
            }
        });
        // ?gc=true: after a full, compacting collection, so what is left is what is still referenced.
        app.MapGet("/stats", (bool? gc) =>
        {
            if (gc == true)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            return Stats.Read();
        });

        var idle = new ManualResetEventSlim();
        for (var i = 0; i < idleThreads; i++)
            new Thread(() => idle.Wait()) { IsBackground = true, Name = "idle" }.Start();

        app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine("ready"));
        app.Run();
    }

    private static string? Arg(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}

internal sealed record Product(int Id, string Name, string Category, decimal Price);
internal sealed record OrderLine(int ProductId, string Name, int Quantity, decimal Total);
internal sealed record Order(int Id, string Customer, OrderLine[] Lines, decimal Total);
internal sealed record Quote(int Key, decimal Price);
internal sealed record ProcessStats(long PeakRssKb, long RssKb, int Threads, int Gen0, int Gen1, int Gen2, long AllocatedBytes, double CpuMs, double PauseMs,
    int Fds, long GcHeapKb, long GcCommittedKb);

internal sealed class Catalog(Product[] products)
{
    private int _next;

    public static Catalog Create(int count)
    {
        string[] adjectives = ["Red", "Blue", "Steel", "Wooden", "Smart", "Mini", "Pro", "Ultra"];
        string[] things = ["Chair", "Lamp", "Kettle", "Desk", "Phone", "Watch", "Bag", "Bottle"];
        return new(Enumerable.Range(0, count)
            .Select(i => new Product(i, $"{adjectives[i % 8]} {things[i / 8 % 8]} {i}", things[i / 8 % 8], Price(i)))
            .ToArray());
    }

    public static decimal Price(int i) => 5 + (i * 7919 % 10_000) / 100m;

    [MethodImpl(MethodImplOptions.NoInlining)]
    public Order[] Orders(int count)
    {
        var seed = Interlocked.Increment(ref _next);
        var orders = new Order[count];
        for (var o = 0; o < count; o++)
        {
            var lines = Enumerable.Range(0, 1 + (seed + o) % 6)
                .Select(l => products[(seed * 31 + o * 17 + l * 101) % products.Length])
                .Where(p => p.Price > 6)
                .GroupBy(p => p.Category)
                .Select(g => new OrderLine(g.First().Id, g.First().Name, g.Count(), g.Sum(p => p.Price)))
                .OrderByDescending(l => l.Total)
                .ToArray();
            orders[o] = new Order(seed * 1000 + o, $"customer-{(seed + o) % 997}", lines, lines.Sum(l => l.Total));
        }
        return orders;
    }
}

internal static class Stats
{
    public static ProcessStats Read()
    {
        long peak = 0, rss = 0;
        if (OperatingSystem.IsLinux())
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:")) peak = Kb(line);
                else if (line.StartsWith("VmRSS:")) rss = Kb(line);
            }
        else
        {
            using var p = Process.GetCurrentProcess();
            (peak, rss) = (p.PeakWorkingSet64 / 1024, p.WorkingSet64 / 1024);
        }
        using var self = Process.GetCurrentProcess();
        // File descriptors other than sockets (the driver's connections come and go): what a recording could leave open.
        var fds = OperatingSystem.IsLinux() ? Directory.EnumerateFileSystemEntries("/proc/self/fd").Count(fd => !IsSocket(fd)) : self.HandleCount;
        var gc = GC.GetGCMemoryInfo();
        return new ProcessStats(peak, rss, self.Threads.Count, GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2),
            GC.GetTotalAllocatedBytes(), self.TotalProcessorTime.TotalMilliseconds, GC.GetTotalPauseDuration().TotalMilliseconds,
            fds, gc.HeapSizeBytes / 1024, gc.TotalCommittedBytes / 1024);
    }

    private static bool IsSocket(string fd)
    {
        try { return new FileInfo(fd).LinkTarget?.StartsWith("socket:", StringComparison.Ordinal) == true; }
        catch (IOException) { return true; } // closed meanwhile
    }

    private static long Kb(string line) => long.Parse(line.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]);
}

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Order[]))]
[JsonSerializable(typeof(Quote))]
[JsonSerializable(typeof(ProcessStats))]
internal sealed partial class ServiceJson : JsonSerializerContext;
