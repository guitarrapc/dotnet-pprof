using DotNetPprof;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Caching.Memory;

// Find, fix and check with pprof, one step at a time, in a web API. The walkthrough is in docs/examples.md.
// Choose the version of each endpoint at start, like deploying a fix:
//
//   dotnet run -c Release                                 # GET /search?q=...  and  GET /report?id=...&t=...  (v0)
//   dotnet run -c Release -- --search v1 --report v1

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Services.AddMemoryCache(o => o.SizeLimit = 1_000);
var app = builder.Build();
var searchVersion = app.Configuration["search"] ?? "v0";
var reportVersion = app.Configuration["report"] ?? "v0";

app.MapPprof(); // Never expose this without protection in production.

var catalog = Catalog.Create(50_000);
app.MapGet("/search", (string q) => searchVersion switch
{
    "v0" => catalog.SearchV0(q),
    "v1" => catalog.SearchV1(q),
    _ => catalog.SearchV2(q),
});

app.MapGet("/report", (int id, long t, IMemoryCache cache) =>
    reportVersion == "v0" ? Reports.GetV0(id, t) : Reports.GetV1(cache, id));

// The symptom of a leak: the heap only grows.
app.MapGet("/stats", (IMemoryCache cache) => new
{
    heapMB = GC.GetGCMemoryInfo().HeapSizeBytes / 1024 / 1024,
    gen2Collections = GC.CollectionCount(2),
    cachedReports = reportVersion == "v0" ? Reports.Count : ((MemoryCache)cache).Count,
});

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

    // v0: the first, careless version. Returns the first 20 matches in name order.
    [MethodImpl(MethodImplOptions.NoInlining)] // keep it as its own frame in profiles, see docs/examples.md
    public Product[] SearchV0(string q)
    {
        var results = new List<Product>();
        foreach (var p in products.OrderBy(p => p.Name))
        {
            if (p.Name.ToLower().Contains(q.ToLower()))
            {
                results.Add(p);
                if (results.Count == 20) break;
            }
        }
        return results.ToArray();
    }

    // v1: pprof showed most of the time on the foreach line, in sorting (OrderBy):
    // all 50,000 products were sorted on every request. Sort them once.
    private Product[]? _byName;
    private Product[] ByName => _byName ??= products.OrderBy(p => p.Name).ToArray();

    [MethodImpl(MethodImplOptions.NoInlining)] // keep it as its own frame in profiles, see docs/examples.md
    public Product[] SearchV1(string q)
    {
        var results = new List<Product>();
        foreach (var p in ByName)
        {
            if (p.Name.ToLower().Contains(q.ToLower()))
            {
                results.Add(p);
                if (results.Count == 20) break;
            }
        }
        return results.ToArray();
    }

    // v2 (final): pprof then showed the ToLower line: two new strings per product and request.
    // Compare without copying.
    [MethodImpl(MethodImplOptions.NoInlining)] // keep it as its own frame in profiles, see docs/examples.md
    public Product[] SearchV2(string q)
    {
        var results = new List<Product>();
        foreach (var p in ByName)
        {
            if (p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(p);
                if (results.Count == 20) break;
            }
        }
        return results.ToArray();
    }
}

static class Reports
{
    // v0: the cache key includes the client's timestamp `t`, so every request adds an entry, and nothing removes one.
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();

    public static int Count => Cache.Count;

    public static int GetV0(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;

    // v1: pprof's heap profile showed the reports of this cache still alive. Key by what the report
    // depends on (id), and give the cache a size limit (AddMemoryCache(o => o.SizeLimit = 1_000)).
    public static int GetV1(IMemoryCache cache, int id) =>
        cache.GetOrCreate($"report:{id}", entry =>
        {
            entry.Size = 1;
            return Render(id);
        })!.Length;

    [MethodImpl(MethodImplOptions.NoInlining)] // keep it as its own frame in profiles, see docs/examples.md
    public static byte[] Render(int id)
    {
        var report = new byte[32 * 1024];
        Random.Shared.NextBytes(report);
        return report;
    }
}
