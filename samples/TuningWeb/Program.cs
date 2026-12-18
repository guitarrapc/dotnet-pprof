using DotNetPprof;
using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;

// Two typical problems in a web API, each with a slow (or leaking) version and a fixed one.
// Start with --fixed to run the fixed versions, like deploying the fix. The walkthrough is in docs/examples.md.
//
//   dotnet run -c Release                # GET /search?q=...  and  GET /report?id=...&t=...
//   dotnet run -c Release -- --fixed
var isFixed = args.Contains("--fixed");

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddMemoryCache(o => o.SizeLimit = 1_000);
var app = builder.Build();

app.MapPprof(); // Never expose this without protection in production.

var catalog = Catalog.Create(50_000);
app.MapGet("/search", (string q) => isFixed ? catalog.SearchFixed(q) : catalog.Search(q));

app.MapGet("/report", (int id, long t, IMemoryCache cache) =>
    isFixed ? ReportsFixed.Get(cache, id) : Reports.Get(id, t));

// The symptom of a leak: the heap only grows.
app.MapGet("/stats", () => new
{
    heapMB = GC.GetGCMemoryInfo().HeapSizeBytes / 1024 / 1024,
    gen2Collections = GC.CollectionCount(2),
    cachedReports = Reports.Count,
});

app.Logger.LogInformation("fixed={Fixed}", isFixed);
app.Run();

sealed record Product(int Id, string Name);

sealed class Catalog(Product[] products)
{
    public static Catalog Create(int count)
    {
        string[] words = ["Red", "Blue", "Steel", "Wooden", "Smart", "Mini", "Pro", "Ultra"];
        string[] things = ["Chair", "Lamp", "Kettle", "Desk", "Phone", "Watch", "Bag", "Bottle"];
        return new(Enumerable.Range(0, count)
            .Select(i => new Product(i, $"{words[i % 8]} {things[i / 8 % 8]} Model {i}"))
            .ToArray());
    }

    // Slow: two new strings for every product on every request.
    public Product[] Search(string q) =>
        products.Where(p => p.Name.ToLower().Contains(q.ToLower())).Take(20).ToArray();

    // Fixed: compare in place, without allocating.
    public Product[] SearchFixed(string q) =>
        products.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(20).ToArray();
}

// Leak: the cache key includes the client's timestamp `t`, so every request adds an entry, and nothing removes one.
static class Reports
{
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();

    public static int Count => Cache.Count;

    public static int Get(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;

    public static byte[] Render(int id)
    {
        var report = new byte[32 * 1024];
        Random.Shared.NextBytes(report);
        return report;
    }
}

// Fixed: the key is what the report depends on (id), and the cache has a size limit.
static class ReportsFixed
{
    public static int Get(IMemoryCache cache, int id) =>
        cache.GetOrCreate($"report:{id}", entry =>
        {
            entry.Size = 1;
            return Reports.Render(id);
        })!.Length;
}
