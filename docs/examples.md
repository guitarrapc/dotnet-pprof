# Examples: find it with pprof, fix it, check it, repeat

Typical tuning work, done the Go way: write the code, take a profile, let pprof tell you which line costs the most, fix that line, take a profile again to check, and repeat until nothing stands out.

Each example starts from a careless first version (**v0**) and fixes one thing per step (**v1**, then **v2**, the final version). All versions are in the samples, so you can run and profile each step yourself:

| Example | App | Problem | Video |
| --- | --- | --- | --- |
| [1. Slow code](#1-console-slow-code-v0--v1--v2) | console ([samples/TuningConsole](../samples/TuningConsole)) | `List.Contains` as a set, then `new Regex` per line | [console-slow.mp4](videos/console-slow.mp4) |
| [2. Memory leak](#2-console-memory-leak-v0--v1) | console | jobs stay subscribed to a static event | [console-leak.mp4](videos/console-leak.mp4) |
| [3. Slow endpoint](#3-aspnet-core-slow-endpoint-v0--v1--v2) | ASP.NET Core ([samples/TuningWeb](../samples/TuningWeb)) | sort on every request, then `ToLower` per item | [web-slow.mp4](videos/web-slow.mp4) |
| [4. Memory leak](#4-aspnet-core-memory-leak-v0--v1) | ASP.NET Core | cache key that never repeats | [web-leak.mp4](videos/web-leak.mp4) |

The videos (2 to 3 minutes each) show the whole loop: the code of each version, the run, `go tool pprof` top and list, the flame graph and source view in the web UI, and why the next change follows from what pprof showed.

You need the .NET SDK and Go (for `go tool pprof`). Numbers below are from a Linux x64 container; yours will differ, the shape will not.

## 1. Console: slow code (v0 → v1 → v2)

[![Console slow code, v0 → v1 → v2](images/video-console-slow.png)](videos/console-slow.mp4)

The app collects the distinct error codes from 200,000 log lines. The whole program is wrapped in one `Pprof.Start`, so every run writes a CPU, allocation and heap profile:

```csharp
using (Pprof.Start(new() { Cpu = $"out/{name}.cpu.pb.gz", Allocs = $"out/{name}.allocs.pb.gz", Heap = $"out/{name}.heap.pb.gz" }))
{
    ...
}
```

### v0: the careless version

```csharp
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
```

```console
$ cd samples/TuningConsole
$ dotnet run -c Release -- slow v0
5000 unique error codes in 200,000 lines
slow-v0: 2604 ms
$ go tool pprof -top -nodecount=3 out/slow-v0.cpu.pb.gz
      flat  flat%   sum%        cum   cum%
    1175ms 61.49% 61.49%     1659ms 86.81%  LogAnalyzerV0.UniqueErrorCodes
     110ms  5.76% 67.24%      200ms 10.47%  System.Linq.Enumerable+RangeSelectIterator`2[System.Int32,System.__Canon].Fill
      70ms  3.66% 70.91%       70ms  3.66%  System.SpanHelpers.SequenceEqual
```

`top` names the function. `list` names the line:

```console
$ go tool pprof -list LogAnalyzerV0.UniqueErrorCodes out/slow-v0.cpu.pb.gz
ROUTINE ======================== LogAnalyzerV0.UniqueErrorCodes in .../samples/TuningConsole/Program.cs
     1.18s      1.66s (flat, cum) 86.81% of Total
         .          .     59:        var codes = new List<string>();
       2ms        2ms     60:        foreach (var line in lines)
         .          .     61:        {
       7ms      328ms     62:            var match = new Regex(@"\[(E\d+)\]").Match(line);
     1.17s      1.33s     63:            if (match.Success && !codes.Contains(match.Groups[1].Value))
```

Line 63 takes 1.33 s: `List.Contains` compares with every code found so far, up to 5,000 per line. Fix the biggest one first.

### v1: a HashSet

```diff
-        var codes = new List<string>();
+        var codes = new HashSet<string>();
         foreach (var line in lines)
         {
             var match = new Regex(@"\[(E\d+)\]").Match(line);
-            if (match.Success && !codes.Contains(match.Groups[1].Value))
+            if (match.Success)
                 codes.Add(match.Groups[1].Value);
```

```console
$ dotnet run -c Release -- slow v1
slow-v1: 1380 ms
$ go tool pprof -list LogAnalyzerV1.UniqueErrorCodes out/slow-v1.cpu.pb.gz
      49ms      606ms (flat, cum) 71.21% of Total
         .        1ms     75:        var codes = new HashSet<string>();
       6ms      540ms     78:            var match = new Regex(@"\[(E\d+)\]").Match(line);
      43ms       65ms     80:                codes.Add(match.Groups[1].Value);
```

Twice as fast. Now line 78 is the biggest: `new Regex` parses and builds the pattern again for every line. In the flame graph it is the wide `Regex..ctor` tower (RegexParser, RegexWriter).

### v2 (final): build the Regex once

```csharp
[GeneratedRegex(@"\[(E\d+)\]")]
private static partial Regex ErrorCode();
...
            var match = ErrorCode().Match(line);
```

```console
$ dotnet run -c Release -- slow v2
slow-v2: 432 ms
$ go tool pprof -top -nodecount=3 out/slow-v2.cpu.pb.gz
      flat  flat%   sum%        cum   cum%
     110ms 36.54% 36.54%      203ms 67.44%  System.Linq.Enumerable+RangeSelectIterator`2[System.Int32,System.__Canon].Fill
      28ms  9.30% 45.85%       73ms 24.25%  System.Runtime.CompilerServices.DefaultInterpolatedStringHandler.AppendFormatted
      26ms  8.64% 54.49%       68ms 22.59%  LogAnalyzerV2.UniqueErrorCodes
```

The analysis is down to 68 ms; most of what is left is generating the test data (`LogFile.Generate`). Nothing in the analysis stands out any more, so this is done: 2,604 ms → 1,380 ms → 432 ms.

## 2. Console: memory leak (v0 → v1)

[![Console memory leak, v0 → v1](images/video-console-leak.png)](videos/console-leak.mp4)

The app runs 20,000 jobs. Each job has a 16 KB buffer and is disposed when done, so the heap should stay flat.

### v0: the careless version

Shortened from the sample:

```csharp
static class Settings
{
    public static event Action? Changed;
}

sealed class Job : IDisposable
{
    private readonly byte[] _buffer = new byte[16 * 1024];

    public Job(bool unsubscribe)
    {
        Settings.Changed += OnSettingsChanged;
    }

    public void Dispose() { }
}

for (var i = 1; i <= jobs; i++)
{
    using var job = new Job(unsubscribe);
    sum += job.Run(i);
}
```

The symptom: the heap only grows.

```console
$ dotnet run -c Release -- leak v0
jobs= 5,000  heap=  79 MB
jobs=10,000  heap= 157 MB
jobs=15,000  heap= 236 MB
jobs=20,000  heap= 315 MB
```

The heap profile has what was allocated while recording and is still alive after the full GC at the end (see [About the heap profile](#about-the-heap-profile)), with the stack that allocated it:

```console
$ go tool pprof -top -nodecount=3 out/leak-v0.heap.pb.gz
Type: inuse_space
      flat  flat%   sum%        cum   cum%
  309.59MB 98.69% 98.69%   309.59MB 98.69%  [alloc] System.Byte[]
    3.36MB  1.07% 99.76%     3.36MB  1.07%  [alloc] System.Action
         0     0% 99.76%   313.07MB 99.80%  Job..ctor
$ go tool pprof -list 'Job..ctor' out/leak-v0.heap.pb.gz
         0   313.07MB (flat, cum) 99.80% of Total
         .   309.47MB    114:    private readonly byte[] _buffer = new byte[16 * 1024];
         .     3.61MB    122:        Settings.Changed += OnSettingsChanged;
```

20,000 jobs × 16 KB ≈ 310 MB: not one disposed job's buffer was freed. The delegates made on line 122 are alive too. The static event holds every subscribed job, and nobody unsubscribes.

The heap profile tells you *what* stays alive and *where it was allocated*. To see *who holds it* (the path from a GC root), take a heap dump with `dotnet-gcdump`.

### v1: unsubscribe in Dispose

```diff
     public void Dispose()
     {
+        Settings.Changed -= OnSettingsChanged;
     }
```

```console
$ dotnet run -c Release -- leak v1
jobs= 5,000  heap=   0 MB
...
jobs=20,000  heap=   0 MB
$ go tool pprof -top out/leak-v1.heap.pb.gz
dotnet-pprof heap: sampled=2926 alive=1 after_last_full_gc=1 full_gcs=9
Duration: 295.12ms, Total samples = 128.02kB
```

No `Job` in the heap profile any more. Done.

## 3. ASP.NET Core: slow endpoint (v0 → v1 → v2)

[![ASP.NET Core slow endpoint, v0 → v1 → v2](images/video-web-slow.png)](videos/web-slow.mp4)

`GET /search?q=...` searches 50,000 products by name and returns the first 20 in name order. The API has `app.MapPprof()`, so you profile it while it runs, under load, with nothing else installed. The version is chosen at start, like deploying a fix:

```console
$ cd samples/TuningWeb
$ ASPNETCORE_URLS=http://127.0.0.1:5300 dotnet run -c Release -- --search v0
$ ../../docs/tapes/load-tuning.sh 40 &     # another terminal: 4 clients searching, 2 asking for reports
```

### v0: the careless version

```csharp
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
```

One request takes 65.9 ms (median, no load). Profile the running API for 5 seconds:

```console
$ go tool pprof 'http://127.0.0.1:5300/debug/pprof/profile?seconds=5'
(pprof) top 5
(pprof) list SearchV0
ROUTINE ======================== Catalog.SearchV0 in .../samples/TuningWeb/Program.cs
     622ms     10.50s (flat, cum) 88.83% of Total
     223ms      9.84s     60:        foreach (var p in products.OrderBy(p => p.Name))
     399ms      664ms     62:            if (p.Name.ToLower().Contains(q.ToLower()))
```

`top` is full of `ArraySortHelper.IntroSort`, and `list` puts 9.84 s of 10.50 s on the `foreach` line: `OrderBy` sorts all 50,000 products on every request, to return 20. In the web UI (`go tool pprof -http=: <URL>`) the flame graph shows the same as a wide `Sort` tower under `SearchV0`; type `Sort` in the search box to highlight it.

### v1: sort once

```diff
+    private Product[]? _byName;
+    private Product[] ByName => _byName ??= products.OrderBy(p => p.Name).ToArray();
...
-        foreach (var p in products.OrderBy(p => p.Name))
+        foreach (var p in ByName)
```

Restart with `--search v1`: 65.9 ms → 6.6 ms. Profile again:

```console
(pprof) list SearchV1
     492ms      2.88s (flat, cum) 47.96% of Total
     489ms      2.88s     82:            if (p.Name.ToLower().Contains(q.ToLower()))
```

Now the `ToLower` line: two new strings per product per request (`TextInfo.ChangeCaseCommon` in the flame graph, about 40% of the CPU).

### v2 (final): compare without copying

```diff
-            if (p.Name.ToLower().Contains(q.ToLower()))
+            if (p.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
```

Restart with `--search v2`: 1.9 ms per request, and the search no longer shows up in `top`; what is left is Kestrel and the JSON response. 65.9 ms → 6.6 ms → 1.9 ms, done.

### Why `[MethodImpl(MethodImplOptions.NoInlining)]` in the sample?

The search methods in the sample have it, with a comment, so that the walkthrough can show their lines. Under load the JIT recompiles hot code with Dynamic PGO and may inline a small method into its caller (here, the endpoint lambda). An inlined method has no frame of its own, and the runtime does not report it in stacks the way Go's does.

dotnet-pprof brings it back from the IL of the call site: the endpoint's statement `catalog.SearchV0(q)` does not call `OrderBy` itself, so the frame between them must be the inlined `SearchV0`. Without the attribute you get:

```console
(pprof) peek Catalog.SearchV0
                                           10204ms   100% |   Program+<>c__DisplayClass0_0.<<Main>$>b__1 (inline)
     632ms  5.44%  5.44%    10204ms 87.77%                | Catalog.SearchV0
                                            9248ms 90.63% |   System.Collections.Generic.ArraySortHelper`1[System.Int32].Sort
```

The time and the callees are right, but an inlined method has no line numbers (its code is mapped to the caller's call), so `list SearchV0` shows the total only. To see its lines, add `NoInlining` while you investigate.

## 4. ASP.NET Core: memory leak (v0 → v1)

[![ASP.NET Core memory leak, v0 → v1](images/video-web-leak.png)](videos/web-leak.mp4)

`GET /report?id=...&t=...` renders a 32 KB report and caches it. `GET /stats` shows the symptom.

### v0: the careless version

```csharp
private static readonly ConcurrentDictionary<string, byte[]> Cache = new();

public static int GetV0(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;

public static byte[] Render(int id)
{
    var report = new byte[32 * 1024];
    Random.Shared.NextBytes(report);
    return report;
}
```

```console
$ curl -s 127.0.0.1:5300/stats
{"heapMB":121,"gen2Collections":1,"cachedReports":3785}
$ curl -s 127.0.0.1:5300/stats
{"heapMB":249,"gen2Collections":2,"cachedReports":6136}
$ go tool pprof 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'
(pprof) top 3
      flat  flat%   sum%        cum   cum%
  157.05MB 97.48% 97.48%   157.05MB 97.48%  [alloc] System.Byte[]
    3.65MB  2.27% 99.74%     3.65MB  2.27%  [alloc] Node[System.String,System.Byte[]]
(pprof) list Reports
ROUTINE ======================== Reports.GetV0 in .../samples/TuningWeb/Program.cs
         .   160.79MB    116:    public static int GetV0(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;
ROUTINE ======================== Reports.Render in .../samples/TuningWeb/Program.cs
         .   156.93MB    130:        var report = new byte[32 * 1024];
```

Of the reports rendered in those 10 seconds, about 157 MB are still alive after a full GC, all allocated on line 130 and called from `GetV0` on line 116. The cache key contains the client's timestamp `t`, so no request ever hits the cache, every request adds an entry, and the dictionary never removes one.

### v1: key by what the report depends on, and bound the cache

```diff
+builder.Services.AddMemoryCache(o => o.SizeLimit = 1_000);
...
-public static int GetV0(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;
+public static int GetV1(IMemoryCache cache, int id) =>
+    cache.GetOrCreate($"report:{id}", entry =>
+    {
+        entry.Size = 1;
+        return Render(id);
+    })!.Length;
```

Restart with `--report v1`:

```console
$ curl -s 127.0.0.1:5300/stats
{"heapMB":17,"gen2Collections":2,"cachedReports":100}
$ go tool pprof -top 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'
Duration: 10.18s, Total samples = 544.09kB
```

100 cached reports (one per id), and the reports are gone from the heap profile. Done.

## About the heap profile

- Go's heap profile is a snapshot since the start of the process, because Go's runtime samples allocations all the time. .NET does not, so dotnet-pprof records for `seconds` (default 30) and keeps the sampled allocations of that window that are still alive at its end. That is the part of a leak that matters: what the app keeps while it runs. Objects allocated before the recording are not in it.
- At the end of the recording it runs a full blocking GC (`GC.Collect()`), like Go's `/debug/pprof/heap?gc=1`. That is a pause for the app.
- Values are estimates from sampling: one random sample about every 100 KB allocated (GC AllocationSampled, scaled to unbiased estimates), followed through each GC by the GC's survival and movement events. A leak of a few objects that are allocated rarely may not be sampled; a steady leak is.
- The profile also has `alloc_space` and `alloc_objects` (SAMPLE menu, or `-sample_index=alloc_space`): everything sampled in the window, alive or not.
- In-process only: `Pprof.Start(new() { Heap = "heap.pb.gz" })` and `/debug/pprof/heap`. Not for BenchmarkDotNet.

## Source lines

`list` and the web UI's source view need line numbers. dotnet-pprof reads them from the app's portable PDB (the default for SDK-style projects) next to the DLL, through the JIT's IL-to-native maps. Without a PDB, frames still have function names, but no lines.

## Recording the videos again

The videos are made by scripts in [docs/video](video): they build the solution, run each version, record the terminal with [VHS](https://github.com/charmbracelet/vhs) and the web UI with Playwright, and put it together with ffmpeg. The numbers in the captions come from the runs.

```console
$ npm install -g playwright      # and: vhs, ttyd, ffmpeg
$ NODE_PATH=$(npm root -g) node docs/video/console-slow.mjs   # also: console-leak, web-slow, web-leak
```
