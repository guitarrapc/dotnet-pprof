# Examples: find it with pprof, fix it, check it

Four typical problems, each found with `go tool pprof`, fixed, and checked again with the same command. Two are slow code, two are memory leaks, in a console app and in an ASP.NET Core API. The code is in [samples/TuningConsole](../samples/TuningConsole/Program.cs) and [samples/TuningWeb](../samples/TuningWeb/Program.cs): each sample has the problem and its fix, and `--fixed` switches to the fix.

If you are new to the commands, start with [usage.md](usage.md). All output here was recorded on Linux x64 with .NET 10 and Go 1.24, Release builds.

| | Console app | ASP.NET Core |
|---|---|---|
| Slow code | [1. A Regex per line and a List used as a set](#1-console-a-regex-per-line-and-a-list-used-as-a-set) (2.8 s → 0.45 s) | [3. ToLower in a search loop](#3-web-tolower-in-a-search-loop) (p50 7.0 ms → 0.9 ms) |
| Memory leak | [2. An event that keeps every job alive](#2-console-an-event-that-keeps-every-job-alive) (315 MB → 0 MB) | [4. A cache key that never repeats](#4-web-a-cache-key-that-never-repeats) (+4 MB/s → flat) |

The loop is the same every time, and the same as in Go:

1. See the symptom: a time, a latency, a heap that only grows.
2. Record a profile while the symptom happens: `cpu` for slow code, `heap` for a leak.
3. `top` and the flame graph point to a function; `peek` shows who calls it and what it calls.
4. Read that function, fix it, and record the same profile again.

## 1. Console: a Regex per line and a List used as a set

The app collects the unique error codes of 200,000 log lines. The whole program is profiled with one line:

```csharp
using (Pprof.Start(new() { Cpu = $"out/{name}.cpu.pb.gz", Allocs = $"out/{name}.allocs.pb.gz", Heap = $"out/{name}.heap.pb.gz" }))
{
    // ... the work ...
}
```

**Symptom**: 2.8 seconds.

```console
$ dotnet run -c Release -- slow
5000 unique error codes in 200,000 lines
slow: 2780 ms
```

**Profile**: `go tool pprof -top out/slow.cpu.pb.gz`

```console
Duration: 3.02s, Total samples = 1989ms (65.94%)
      flat  flat%   sum%        cum   cum%
    1195ms 60.08% 60.08%     1745ms 87.73%  LogAnalyzer.UniqueErrorCodes
     117ms  5.88% 65.96%      199ms 10.01%  System.Linq.Enumerable+RangeSelectIterator`2[...].Fill
      72ms  3.62% 69.58%       72ms  3.62%  System.SpanHelpers.SequenceEqual(...)
      63ms  3.17% 72.75%       67ms  3.37%  System.Text.RegularExpressions.RegexInterpreter.TryMatchAtCurrentPosition
      42ms  2.11% 74.86%      131ms  6.59%  System.Collections.Generic.EqualityComparer`1[System.__Canon].IndexOf
      41ms  2.06% 76.92%      116ms  5.83%  System.Text.RegularExpressions.RegexParser.ScanRegex()
      ...
```

![CPU flame graph: LogAnalyzer.UniqueErrorCodes takes most of the time](images/console-slow-flamegraph.png)

88% of the time is in `LogAnalyzer.UniqueErrorCodes`. `peek` shows what it calls:

```console
$ go tool pprof -peek 'LogAnalyzer.UniqueErrorCodes' out/slow.cpu.pb.gz
      flat  flat%   sum%        cum   cum%   calls calls% + context
----------------------------------------------------------+-------------
                                            1745ms   100% |   Program.<Main>$(class System.String[])
    1195ms 60.08% 60.08%     1745ms 87.73%                | LogAnalyzer.UniqueErrorCodes
                                             299ms 17.13% |   System.Text.RegularExpressions.Regex..ctor(...)
                                             157ms  9.00% |   System.Collections.Generic.List`1[System.__Canon].Contains
                                              81ms  4.64% |   System.Text.RegularExpressions.Regex.RunSingleMatch(...)
```

- `Regex..ctor` (with `RegexParser` and `RegexWriter` under it): a Regex is parsed and built again for every line.
- `List.Contains`, `IndexOf`, `SequenceEqual`: a linear search through the codes found so far, for every line. Most of the 60% `flat` is this loop too: the JIT inlined `List.Contains` into the caller in Release, so its time shows as the caller's own (see [Known limitations](../README.md#known-limitations)).

**Fix**: build the Regex once (here at compile time with `[GeneratedRegex]`), and use a `HashSet` for the set.

```diff
-    public static List<string> UniqueErrorCodes(string[] lines)
+    [GeneratedRegex(@"\[(E\d+)\]")]
+    private static partial Regex ErrorCode();
+
+    public static HashSet<string> UniqueErrorCodes(string[] lines)
     {
-        var codes = new List<string>();
+        var codes = new HashSet<string>();
         foreach (var line in lines)
         {
-            var match = new Regex(@"\[(E\d+)\]").Match(line);
-            if (match.Success && !codes.Contains(match.Groups[1].Value))
-                codes.Add(match.Groups[1].Value);
+            var match = ErrorCode().Match(line);
+            if (match.Success)
+                codes.Add(match.Groups[1].Value);
         }
```

**Check**: 2780 ms → 448 ms.

```console
$ dotnet run -c Release -- slow --fixed
5000 unique error codes in 200,000 lines
slow-fixed: 448 ms
$ go tool pprof -top out/slow-fixed.cpu.pb.gz
Duration: 708.21ms, Total samples = 314ms (44.34%)
      flat  flat%   sum%        cum   cum%
     118ms 37.58% 37.58%      200ms 63.69%  System.Linq.Enumerable+RangeSelectIterator`2[...].Fill
      31ms  9.87% 47.45%       69ms 21.97%  System.Runtime.CompilerServices.DefaultInterpolatedStringHandler.AppendFormatted(...)
      29ms  9.24% 56.69%       82ms 26.11%  LogAnalyzerFixed.UniqueErrorCodes
```

The biggest part is now `LogFile.Generate`, which only makes the test data. The analysis itself is 82 ms.

![CPU flame graph after the fix: test data generation is now the biggest part](images/console-slow-fixed-flamegraph.png)

## 2. Console: an event that keeps every job alive

The app runs 20,000 jobs. Each job has a 16 KB buffer and subscribes to a static event:

```csharp
static class Settings
{
    public static event Action? Changed;
}

sealed class Job : IDisposable
{
    private readonly byte[] _buffer = new byte[16 * 1024];

    public Job(bool unsubscribeOnDispose)
    {
        _unsubscribeOnDispose = unsubscribeOnDispose;
        Settings.Changed += OnSettingsChanged;
    }
    ...
}
```

**Symptom**: the heap grows with every job, after a full GC too.

```console
$ dotnet run -c Release -- leak
jobs= 5,000  heap=  79 MB
jobs=10,000  heap= 157 MB
jobs=15,000  heap= 236 MB
jobs=20,000  heap= 315 MB
```

**Why the allocation profile is not enough**: `allocs` shows what was allocated, not what is still alive. The leaking version and the fixed version allocate exactly the same, so their `allocs` profiles look the same (317.88 MB and 317.18 MB, both 97% `byte[]`). Go answers this question with the heap profile, and so does dotnet-pprof.

**Profile**: `go tool pprof -top out/leak.heap.pb.gz`. The heap profile shows the sampled allocations of the recording that are still alive at its end, after a full GC (`inuse_space`, the default view):

```console
dotnet-pprof heap: sampled=2937 alive=2896 after_last_full_gc=1 full_gcs=5
Type: inuse_space
Duration: 499.20ms, Total samples = 313.73MB
      flat  flat%   sum%        cum   cum%
  309.82MB 98.76% 98.76%   309.82MB 98.76%  [alloc] System.Byte[]
    3.25MB  1.04% 99.79%     3.25MB  1.04%  [alloc] System.Action
         0     0% 99.79%   156.28MB 49.81%  Job..ctor(bool)
         0     0% 99.79%   313.21MB 99.83%  JobRunner.Run(int32,bool)
```

![Heap flame graph: every byte[] allocated for the jobs is still alive](images/console-leak-heap-flamegraph.png)

314 MB of what the jobs allocated is still alive: the job buffers (`byte[]`, allocated in `Job..ctor`; half of the samples show directly under `JobRunner.Run` because the JIT inlined the constructor there) and the event's delegates (`System.Action`). So the jobs themselves are alive when they should be garbage. The heap profile says *what* stays alive and *where it was allocated*. *Who holds it* is the next question: here the only reference from outside the job is `Settings.Changed += OnSettingsChanged`, a static event that holds a delegate to every job. (For a reference chain you cannot guess from the code, `dotnet-gcdump` shows the roots.)

**Fix**: unsubscribe when the job is done (in the sample, `--fixed` turns this on).

```diff
     public void Dispose()
     {
-        // (nothing)
+        Settings.Changed -= OnSettingsChanged;
     }
```

**Check**: 315 MB → 0 MB, and the heap profile is empty apart from the profiler's own buffers.

```console
$ dotnet run -c Release -- leak --fixed
jobs= 5,000  heap=   0 MB
jobs=10,000  heap=   0 MB
jobs=15,000  heap=   0 MB
jobs=20,000  heap=   0 MB
$ go tool pprof -top out/leak-fixed.heap.pb.gz
dotnet-pprof heap: sampled=2927 alive=2 after_last_full_gc=1 full_gcs=9
Duration: 312.16ms, Total samples = 229.67kB
```

## 3. Web: ToLower in a search loop

`GET /search?q=...` searches 50,000 product names:

```csharp
public Product[] Search(string q) =>
    products.Where(p => p.Name.ToLower().Contains(q.ToLower())).Take(20).ToArray();
```

**Symptom**: 7 ms per request with no other load (p50 7.0 ms, p90 8.6 ms).

**Profile**: while the API is under load ([docs/tapes/load-tuning.sh](tapes/load-tuning.sh) sends search and report requests), record 5 seconds of CPU:

```console
$ go tool pprof -http=: 'http://127.0.0.1:5300/debug/pprof/profile?seconds=5'
```

![CPU flame graph of the API: Catalog.Search and TextInfo.ChangeCaseCommon (ToLower)](images/web-slow-flamegraph.png)

```console
(pprof) top 4
      flat  flat%   sum%        cum   cum%
    1038ms 21.14% 21.14%     1296ms 26.40%  System.Globalization.TextInfo.ChangeCaseCommon(class System.String)
     933ms 19.01% 40.15%     2364ms 48.16%  Catalog.Search(class System.String)
     731ms 14.89% 55.04%     1017ms 20.72%  System.Threading.LowLevelLifoSemaphore.Wait(int32,bool)
     666ms 13.57% 68.61%      666ms 13.57%  ?
```

Half of the CPU time is `Catalog.Search`, and half of that is `TextInfo.ChangeCaseCommon`: `ToLower()`, which makes a new string for every product (and for `q`) on every request. The allocation profile (`/debug/pprof/allocs`) shows the same thing from the other side: `[alloc] System.String` under `Catalog.Search`.

**Fix**: compare without changing the case of a copy.

```diff
 public Product[] Search(string q) =>
-    products.Where(p => p.Name.ToLower().Contains(q.ToLower())).Take(20).ToArray();
+    products.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(20).ToArray();
```

**Check**: p50 7.0 ms → 0.9 ms (p90 8.6 ms → 1.0 ms). Under the same load, the search is now 20% of the CPU samples instead of 48%, and `ChangeCaseCommon` is gone:

```console
      flat  flat%   sum%        cum   cum%
     646ms 26.54% 26.54%      951ms 39.07%  System.Threading.LowLevelLifoSemaphore.Wait(int32,bool)
     373ms 15.32% 41.87%      374ms 15.37%  ?
     305ms 12.53% 54.40%      305ms 12.53%  System.Threading.LowLevelLifoSemaphore.WaitForSignal(int32)
     278ms 11.42% 65.82%      478ms 19.64%  Catalog.SearchFixed(class System.String)
      90ms  3.70% 80.69%      160ms  6.57%  System.Globalization.Ordinal.IndexOfOrdinalIgnoreCase
```

![CPU flame graph after the fix](images/web-slow-fixed-flamegraph.png)

`?` is code without a managed method name (native code of the runtime). `LowLevelLifoSemaphore.Wait` is the thread pool waiting for work.

## 4. Web: a cache key that never repeats

`GET /report?id=...&t=...` caches rendered reports (32 KB each). The client adds a timestamp `t`, and the cache key includes it:

```csharp
static class Reports
{
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new();

    public static int Get(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;
}
```

**Symptom**: the heap only grows. The sample has a `/stats` endpoint; in a real service, look at your metrics or `dotnet-counters`.

**Profile**: record the heap for 10 seconds. What was allocated in those 10 seconds and is still alive at the end is what the app keeps:

```console
$ go tool pprof 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'
```

![curl /stats twice, then go tool pprof on /debug/pprof/heap, top and peek](images/web-leak.gif)

```console
{"heapMB":33,"gen2Collections":2,"cachedReports":813}
{"heapMB":53,"gen2Collections":2,"cachedReports":1361}
...
dotnet-pprof heap: sampled=53842 alive=323 after_last_full_gc=129 full_gcs=1
Type: inuse_space
Duration: 10.32s, Total samples = 36.58MB
(pprof) top 4
      flat  flat%   sum%        cum   cum%
   34.39MB 94.01% 94.01%    34.39MB 94.01%  [alloc] System.Byte[]
    1.12MB  3.06% 97.07%     1.12MB  3.06%  [alloc] Node[System.String,System.Byte[]]
    0.20MB  0.56% 97.62%     0.20MB  0.56%  [alloc] System.String
(pprof) peek Reports.Get
         0     0%     0%    35.54MB 97.16%                | Reports.Get(int32,int64)
                                           34.26MB 96.41% |   [alloc] System.Byte[]
                                            1.12MB  3.15% |   [alloc] Node[System.String,System.Byte[]]
                                            0.16MB  0.44% |   System.Collections.Concurrent.ConcurrentDictionary`2[...].GrowTable
```

![Heap flame graph: Reports.Get keeps the byte[] and the dictionary nodes](images/web-leak-heap-flamegraph.png)

In 10 seconds the API kept 36 MB, and 97% of it was allocated by `Reports.Get`: the rendered reports (`byte[]`) and the dictionary's entries (`Node[String, Byte[]]`). The search allocated far more in the same 10 seconds (53,842 samples in total, about 5 GB), but none of it is alive: only what is kept shows here.

**Fix**: the key is what the report depends on (`id`), and the cache has a size limit.

```diff
-    public static int Get(int id, long t) => Cache.GetOrAdd($"report:{id}:{t}", _ => Render(id)).Length;
+    public static int Get(IMemoryCache cache, int id) =>
+        cache.GetOrCreate($"report:{id}", entry =>
+        {
+            entry.Size = 1;   // builder.Services.AddMemoryCache(o => o.SizeLimit = 1_000);
+            return Reports.Render(id);
+        })!.Length;
```

**Check**: under the same load, the heap stays at 9 MB, and the heap profile has only the profiler's own buffers:

```console
{"heapMB":9,"gen2Collections":0,"cachedReports":0}
{"heapMB":9,"gen2Collections":0,"cachedReports":0}
{"heapMB":9,"gen2Collections":1,"cachedReports":0}
$ go tool pprof -top 'http://127.0.0.1:5300/debug/pprof/heap?seconds=10'
dotnet-pprof heap: sampled=554 alive=3 after_last_full_gc=3 full_gcs=2
Duration: 10.23s, Total samples = 332.24kB
```

## About the heap profile

- Go's heap profile is a snapshot since the start of the process, because Go's runtime samples allocations all the time. .NET does not, so dotnet-pprof records for `seconds` (default 30) and keeps the sampled allocations of that window that are still alive at its end. That is the part of a leak that matters: what the app keeps while it runs. Objects allocated before the recording are not in it.
- At the end of the recording it runs a full blocking GC (`GC.Collect()`), like Go's `/debug/pprof/heap?gc=1`. That is a pause for the app.
- Values are estimates from sampling: one sample about every 100 KB allocated (GC AllocationTick), followed through each GC by the GC's survival and movement events. A leak of a few objects that are allocated rarely may not be sampled; a steady leak is.
- The profile also has `alloc_space` and `alloc_objects` (SAMPLE menu, or `-sample_index=alloc_space`): everything sampled in the window, alive or not.
- In-process only: `Pprof.Start(new() { Heap = "heap.pb.gz" })` and `/debug/pprof/heap`. Not for BenchmarkDotNet.

## Recording these images again

```console
$ dotnet build -c Release
$ (cd samples/TuningConsole && dotnet run -c Release -- slow)        # and: slow --fixed, leak, leak --fixed
$ (cd samples/TuningWeb && ASPNETCORE_URLS=http://127.0.0.1:5300 dotnet run -c Release)   # add -- --fixed for the fix
$ docs/tapes/load-tuning.sh 40 &
$ go tool pprof -http=: 'http://127.0.0.1:5300/debug/pprof/profile?seconds=5'
$ vhs docs/tapes/web-leak.tape   # starts the web sample and the load itself
```
